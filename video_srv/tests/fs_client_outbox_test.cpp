// Live regression for the video_srv -> VmsFs ingest outbox: a record must stay on disk until
// VmsFs answers, a kill before the acknowledgement must leave it for the next start, and a retry
// must repeat the same request (same clip file path), never mint a new recording.
//
// Driven by scripts/tests/cpp-fs-outbox-test.sh; the binary plays both sides so the test can kill
// one process while the other keeps serving or records what arrived.

#include <chrono>
#include <cstdlib>
#include <fstream>
#include <iostream>
#include <string>
#include <thread>

#include <grpcpp/grpcpp.h>
#include <google/protobuf/util/json_util.h>

#include "logger/logger.h"
#include "vms_fs.grpc.pb.h"
#include "grpc_layer/fs_client.h"

namespace {

std::string read_file(const std::string& path)
{
  std::ifstream in(path, std::ios::binary);
  if (!in)
    return {};
  std::string value((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
  while (!value.empty() && (value.back() == '\n' || value.back() == '\r' || value.back() == ' '))
    value.pop_back();
  return value;
}

void append_line(const std::string& path, const std::string& line)
{
  std::ofstream out(path, std::ios::app | std::ios::binary);
  out << line << '\n';
  out.flush();
}

class FakeFsService final : public vms::fs::FsService::Service
{
public:
  FakeFsService(std::string mode_file, std::string record_file)
    : m_mode_file(std::move(mode_file)), m_record_file(std::move(record_file))
  {
  }

  grpc::Status IngestClip(
    grpc::ServerContext* context,
    const vms::fs::IngestClipRequest* request,
    vms::fs::OperationStatus* response) override
  {
    std::string json;
    (void)google::protobuf::util::MessageToJsonString(*request, &json);
    append_line(m_record_file, json);
    const auto mode = read_file(m_mode_file);
    if (mode == "hang")
    {
      while (!context->IsCancelled())
        std::this_thread::sleep_for(std::chrono::milliseconds(20));
      return grpc::Status::OK;
    }
    if (mode == "permanent")
    {
      response->set_status(vms::fs::OperationStatus::PERMANENT_FAILURE);
      response->set_message("permanently rejected by the test");
      return grpc::Status::OK;
    }
    if (mode == "retryable")
    {
      response->set_status(vms::fs::OperationStatus::RETRYABLE_FAILURE);
      response->set_message("VmsFs unavailable in the test");
      return grpc::Status::OK;
    }
    response->set_status(vms::fs::OperationStatus::SUCCESS);
    response->set_clip_uid("00000000-0000-0000-0000-000000000001");
    return grpc::Status::OK;
  }

private:
  std::string m_mode_file;
  std::string m_record_file;
};

}

int main(int argc, char** argv)
{
  const std::string command = argc > 1 ? argv[1] : "";
  if (command == "server")
  {
    if (argc < 5)
    {
      std::cerr << "usage: server <port> <mode-file> <record-file>\n";
      return 2;
    }
    FakeFsService service(argv[3], argv[4]);
    grpc::ServerBuilder builder;
    builder.AddListeningPort(
      std::string("127.0.0.1:") + argv[2], grpc::InsecureServerCredentials());
    builder.RegisterService(&service);
    auto server = builder.BuildAndStart();
    if (!server)
    {
      std::cerr << "failed to start fake FsService\n";
      return 2;
    }
    server->Wait();
    return 0;
  }

  if (command == "client")
  {
    // Both client roles are the real fs_client over the storage root given by the script.
    if (std::getenv("VMS_LOG_PATH"))
      logger::instance().init("fs_client_outbox_test");
    fs_client::set_fs_app_id("vmsfs");
    auto& client = fs_client::instance();
    if (argc > 2 && std::string(argv[2]) == "enqueue")
    {
      const auto now = std::chrono::system_clock::now();
      client.enqueue_ingest_clip(
        "11111111-1111-1111-1111-111111111111", "main",
        "22222222-2222-2222-2222-222222222222",
        "camera-1/20261231/segment-0001.mp4",
        now, now + std::chrono::seconds(10), 123456, false, "live", 3);
    }
    // Stay alive for the script to observe and kill at the chosen point.
    for (;;)
      std::this_thread::sleep_for(std::chrono::milliseconds(50));
  }

  std::cerr << "usage: server <port> <mode-file> <record-file> | client [enqueue]\n";
  return 2;
}
