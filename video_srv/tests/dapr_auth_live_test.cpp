// Live check of the Dapr token contract used by the C++ clients and callbacks:
//   server            a gRPC app (AppCallback + CfgService) that validates APP_API_TOKEN
//   client            real video_srv/grpc_layer clients (state, pub/sub, invocation) through a
//                     real daprd sidecar; roitrc's publisher has its own test beside it
//   denied            the same clients with a wrong/absent DAPR_API_TOKEN must be refused
//   callback-check    direct callbacks with and without the app token
#include "dapr_auth.h"

#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <fstream>
#include <iostream>
#include <memory>
#include <string>
#include <thread>

#include <grpcpp/grpcpp.h>

#include "dapr/proto/common/v1/common.pb.h"
#include "dapr/proto/runtime/v1/appcallback.grpc.pb.h"
#include "dapr/proto/runtime/v1/dapr.grpc.pb.h"
#include "grpc_layer/cfg_client.h"
#include "grpc_layer/dapr_publisher.h"
#include "grpc_layer/state_store_client.h"
#include "vms_cfg.grpc.pb.h"

namespace {

std::string env_or(const char* key, const char* fallback = "")
{
  const char* value = std::getenv(key);
  return value && *value ? std::string(value) : std::string(fallback);
}

void record(const std::string& line)
{
  const std::string path = env_or("RECORD_FILE");
  if (path.empty()) return;
  std::ofstream out(path, std::ios::app);
  out << line << "\n";
}

class MockCallback final : public dapr::proto::runtime::v1::AppCallback::Service
{
public:
  grpc::Status OnInvoke(grpc::ServerContext* context,
    const dapr::proto::common::v1::InvokeRequest*, dapr::proto::common::v1::InvokeResponse* response) override
  {
    if (auto denied = dapr_auth::check_app_token(context); !denied.ok()) return denied;
    response->set_content_type("text/plain");
    return grpc::Status::OK;
  }

  grpc::Status ListTopicSubscriptions(grpc::ServerContext*,
    const google::protobuf::Empty*, dapr::proto::runtime::v1::ListTopicSubscriptionsResponse* response) override
  {
    auto* sub = response->add_subscriptions();
    sub->set_pubsub_name(env_or("PUBSUB_NAME", "orderpubsub"));
    sub->set_topic(env_or("PROBE_TOPIC", "probe-topic"));
    sub->mutable_routes()->set_default_("probe-topic");
    return grpc::Status::OK;
  }

  grpc::Status OnTopicEvent(grpc::ServerContext* context,
    const dapr::proto::runtime::v1::TopicEventRequest* request,
    dapr::proto::runtime::v1::TopicEventResponse* response) override
  {
    if (auto denied = dapr_auth::check_app_token(context); !denied.ok())
    {
      record("denied-topic-event");
      return denied;
    }
    record("event:" + std::string(request->data()));
    response->set_status(dapr::proto::runtime::v1::TopicEventResponse::SUCCESS);
    return grpc::Status::OK;
  }

  grpc::Status ListInputBindings(grpc::ServerContext*,
    const google::protobuf::Empty*, dapr::proto::runtime::v1::ListInputBindingsResponse*) override
  {
    return grpc::Status::OK;
  }

  grpc::Status OnBindingEvent(grpc::ServerContext*,
    const dapr::proto::runtime::v1::BindingEventRequest*,
    dapr::proto::runtime::v1::BindingEventResponse*) override
  {
    return grpc::Status::OK;
  }
};

class MockCfg final : public vms::cfg::CfgService::Service
{
public:
  grpc::Status ListDevices(grpc::ServerContext* context,
    const vms::cfg::ListDevicesRequest*, vms::cfg::ListDevicesResponse*) override
  {
    if (auto denied = dapr_auth::check_app_token(context); !denied.ok())
    {
      record("denied-list-devices");
      return denied;
    }
    record("list-devices-ok");
    return grpc::Status::OK;
  }
};

int run_server()
{
  const std::string port = env_or("APP_PORT");
  if (port.empty())
  {
    std::cerr << "APP_PORT is required\n";
    return 2;
  }
  MockCallback callback;
  MockCfg cfg;
  grpc::ServerBuilder builder;
  builder.AddListeningPort("127.0.0.1:" + port, grpc::InsecureServerCredentials());
  builder.RegisterService(&callback);
  builder.RegisterService(&cfg);
  auto server = builder.BuildAndStart();
  if (!server)
  {
    std::cerr << "server failed to start\n";
    return 3;
  }
  record("ready");
  std::cout << "READY" << std::endl;
  server->Wait();
  return 0;
}

int run_client()
{
  state_store_client state;
  state.save_heartbeat();

  dapr_publisher pub;
  if (!pub.publish_json(env_or("PROBE_TOPIC", "probe-topic"), "cpp-vms-event"))
  {
    std::cerr << "video_srv publisher was refused\n";
    return 10;
  }

  cfg_client cfg;
  camera_list cameras;
  if (!cfg.list_cameras(cameras))
  {
    std::cerr << "video_srv cfg invocation was refused\n";
    return 12;
  }

  auto channel = grpc::CreateChannel("127.0.0.1:" + env_or("DAPR_GRPC_PORT"),
    grpc::InsecureChannelCredentials());
  auto stub = dapr::proto::runtime::v1::Dapr::NewStub(channel);
  dapr::proto::runtime::v1::GetStateRequest request;
  request.set_store_name(env_or("DAPR_STATE_STORE_NAME", "statestore"));
  request.set_key("ms-status-" + env_or("APP_ID"));
  dapr::proto::runtime::v1::GetStateResponse response;
  grpc::ClientContext context;
  dapr_auth::add_api_token(context);
  context.set_deadline(std::chrono::system_clock::now() + std::chrono::seconds(5));
  auto status = stub->GetState(&context, request, &response);
  if (!status.ok())
  {
    std::cerr << "state read failed: " << status.error_message() << "\n";
    return 13;
  }
  if (response.data().find("online") == std::string::npos)
  {
    std::cerr << "state heartbeat missing: '" << response.data() << "'\n";
    return 14;
  }
  std::cout << "client ok" << std::endl;
  return 0;
}

int run_denied()
{
  auto channel = grpc::CreateChannel("127.0.0.1:" + env_or("DAPR_GRPC_PORT"),
    grpc::InsecureChannelCredentials());
  auto stub = dapr::proto::runtime::v1::Dapr::NewStub(channel);
  dapr::proto::runtime::v1::SaveStateRequest save;
  save.set_store_name(env_or("DAPR_STATE_STORE_NAME", "statestore"));
  save.add_states()->set_key("denied-probe");
  google::protobuf::Empty empty;
  grpc::ClientContext context;
  context.set_deadline(std::chrono::system_clock::now() + std::chrono::seconds(3));
  if (stub->SaveState(&context, save, &empty).ok())
  {
    std::cerr << "state API accepted a request without a valid token\n";
    return 20;
  }
  dapr_publisher pub;
  if (pub.publish_json("probe-topic", "denied"))
  {
    std::cerr << "publisher accepted a request without a valid token\n";
    return 21;
  }
  cfg_client cfg;
  camera_list cameras;
  if (cfg.list_cameras(cameras))
  {
    std::cerr << "invocation accepted a request without a valid token\n";
    return 23;
  }
  std::cout << "denied ok" << std::endl;
  return 0;
}

int run_callback_check()
{
  auto channel = grpc::CreateChannel("127.0.0.1:" + env_or("APP_PORT"),
    grpc::InsecureChannelCredentials());
  auto cfg = vms::cfg::CfgService::NewStub(channel);
  vms::cfg::ListDevicesRequest listRequest;
  vms::cfg::ListDevicesResponse listResponse;
  {
    grpc::ClientContext context;
    if (cfg->ListDevices(&context, listRequest, &listResponse).ok())
    {
      std::cerr << "gRPC app callback accepted a call without the app token\n";
      return 30;
    }
  }
  {
    grpc::ClientContext context;
    context.AddMetadata("dapr-api-token", env_or("APP_API_TOKEN"));
    auto status = cfg->ListDevices(&context, listRequest, &listResponse);
    if (!status.ok())
    {
      std::cerr << "gRPC app callback refused the app token: " << status.error_message() << "\n";
      return 31;
    }
  }
  auto callback = dapr::proto::runtime::v1::AppCallback::NewStub(channel);
  dapr::proto::runtime::v1::TopicEventRequest event;
  event.set_data("direct");
  dapr::proto::runtime::v1::TopicEventResponse eventResponse;
  {
    grpc::ClientContext context;
    if (callback->OnTopicEvent(&context, event, &eventResponse).ok())
    {
      std::cerr << "topic callback accepted a call without the app token\n";
      return 32;
    }
  }
  {
    grpc::ClientContext context;
    context.AddMetadata("dapr-api-token", env_or("APP_API_TOKEN"));
    auto status = callback->OnTopicEvent(&context, event, &eventResponse);
    if (!status.ok())
    {
      std::cerr << "topic callback refused the app token: " << status.error_message() << "\n";
      return 33;
    }
  }
  std::cout << "callback-check ok" << std::endl;
  return 0;
}

} // namespace

int main(int argc, char** argv)
{
  if (argc != 2)
  {
    std::cerr << "usage: dapr_auth_live_test server|client|denied|callback-check\n";
    return 2;
  }
  const std::string mode = argv[1];
  if (mode == "server") return run_server();
  if (mode == "client") return run_client();
  if (mode == "denied") return run_denied();
  if (mode == "callback-check") return run_callback_check();
  std::cerr << "unknown mode: " << mode << "\n";
  return 2;
}
