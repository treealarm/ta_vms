// Regression for the Node write gate in video_srv (plan 47d §3): only explicit write admission
// and a valid applied configuration copy let cameras start. A refused or unavailable local VmsCfg
// RPC must not configure cameras through an addressed update, reload or resync; an explicit
// refusal stops running cameras, an unavailable RPC only stops new ones and confirms no generation.
//
// The real cfg_client and config_subscriber run against a fake gRPC CfgService on localhost; the
// camera manager, edge import manager and fs client are lightweight stubs because this test checks
// the gate and reconcile decisions, not media pipelines.

#include <chrono>
#include <cstdlib>
#include <functional>
#include <iostream>
#include <map>
#include <mutex>
#include <string>
#include <vector>

#include <grpcpp/grpcpp.h>

#include "camera_manager.h"
#include "config_subscriber.h"
#include "edge_import/edge_import_manager.h"
#include "grpc_layer/fs_client.h"
#include "vms_cfg.grpc.pb.h"

namespace {

struct report_entry
{
  std::uint64_t generation = 0;
  std::string error;
};

class FakeCfgService final : public vms::cfg::CfgService::Service
{
public:
  mutable std::mutex mutex;
  std::string admission_state = "read_only";
  std::string admission_detail = "operator confirmation required";
  std::string apply_status = "applied";
  std::string apply_detail;
  bool fail_admission = false;
  bool fail_apply_state = false;
  bool fail_generation = false;
  std::uint64_t generation = 1;
  std::vector<report_entry> reports;
  int get_device_calls = 0;
  int media_mtx_calls = 0;
  int list_devices_calls = 0;

  grpc::Status GetNodeWriteAdmission(
    grpc::ServerContext*, const google::protobuf::Empty*,
    vms::cfg::NodeWriteAdmissionState* response) override
  {
    std::lock_guard lock(mutex);
    if (fail_admission)
      return grpc::Status(grpc::StatusCode::UNAVAILABLE, "admission rpc down");
    response->set_state(admission_state);
    response->set_detail(admission_detail);
    return grpc::Status::OK;
  }

  grpc::Status GetNodeConfigApplyState(
    grpc::ServerContext*, const google::protobuf::Empty*,
    vms::cfg::NodeConfigApplyState* response) override
  {
    std::lock_guard lock(mutex);
    if (fail_apply_state)
      return grpc::Status(grpc::StatusCode::UNAVAILABLE, "apply state rpc down");
    response->set_status(apply_status);
    response->set_detail(apply_detail);
    response->set_server_id("test-node");
    response->set_generation(generation);
    return grpc::Status::OK;
  }

  grpc::Status GetNodeConfigGeneration(
    grpc::ServerContext*, const vms::cfg::NodeConfigGenerationRequest* request,
    vms::cfg::NodeConfigGeneration* response) override
  {
    std::lock_guard lock(mutex);
    if (fail_generation)
      return grpc::Status(grpc::StatusCode::UNAVAILABLE, "generation rpc down");
    response->set_server_id(request->server_id());
    response->set_generation(generation);
    return grpc::Status::OK;
  }

  grpc::Status ReportNodeConfigConsumer(
    grpc::ServerContext*, const vms::cfg::ReportNodeConfigConsumerRequest* request,
    vms::cfg::OperationStatus* response) override
  {
    std::lock_guard lock(mutex);
    reports.push_back({ request->generation(), request->error() });
    response->set_success(true);
    return grpc::Status::OK;
  }

  grpc::Status ListMediaMtxServers(
    grpc::ServerContext*, const vms::cfg::ListMediaMtxServersRequest*,
    vms::cfg::ListMediaMtxServersResponse*) override
  {
    std::lock_guard lock(mutex);
    ++media_mtx_calls;
    return grpc::Status::OK;
  }

  grpc::Status ListDevices(
    grpc::ServerContext*, const vms::cfg::ListDevicesRequest*,
    vms::cfg::ListDevicesResponse*) override
  {
    std::lock_guard lock(mutex);
    ++list_devices_calls;
    return grpc::Status::OK;
  }

  grpc::Status GetDevice(
    grpc::ServerContext*, const vms::cfg::GetDeviceRequest* request,
    vms::cfg::GetDeviceResponse* response) override
  {
    std::lock_guard lock(mutex);
    ++get_device_calls;
    response->set_found(true);
    auto* device = response->mutable_device();
    device->mutable_summary()->set_enabled(true);
    device->mutable_summary()->set_container_id("test-node");
    device->mutable_camera()->set_camera_id(request->id());
    device->mutable_camera()->set_server_id("test-node");
    return grpc::Status::OK;
  }

  grpc::Status ListCameraAssignmentStops(
    grpc::ServerContext*, const google::protobuf::Empty*,
    vms::cfg::CameraAssignmentStopList*) override
  {
    return grpc::Status::OK;
  }

  grpc::Status ListDevicePurgeBarriers(
    grpc::ServerContext*, const google::protobuf::Empty*,
    vms::cfg::DevicePurgeBarrierList*) override
  {
    return grpc::Status::OK;
  }

  void reset_counters()
  {
    std::lock_guard lock(mutex);
    reports.clear();
    get_device_calls = 0;
    media_mtx_calls = 0;
    list_devices_calls = 0;
  }

  report_entry last_report()
  {
    std::lock_guard lock(mutex);
    return reports.empty() ? report_entry{} : reports.back();
  }

  bool has_success_report()
  {
    std::lock_guard lock(mutex);
    for (const auto& entry : reports)
      if (entry.error.empty())
        return true;
    return false;
  }

  int report_count()
  {
    std::lock_guard lock(mutex);
    return static_cast<int>(reports.size());
  }
};

std::map<std::string, camera_manager::camera_info> g_cameras;
int g_configure_calls = 0;
int g_remove_calls = 0;

void reset_cameras()
{
  g_cameras.clear();
  g_configure_calls = 0;
  g_remove_calls = 0;
}

void add_running_camera(const std::string& camera_id)
{
  camera_manager::camera_info info;
  info.camera_id = camera_id;
  g_cameras[camera_id] = info;
}

bool has_camera(const std::string& camera_id)
{
  return g_cameras.count(camera_id) > 0;
}

int g_failures = 0;

void check(bool condition, const std::string& what)
{
  if (condition)
  {
    std::cout << "ok   " << what << "\n";
  }
  else
  {
    std::cout << "FAIL " << what << "\n";
    ++g_failures;
  }
}

}  // namespace

// Minimal camera manager stub: config_subscriber only configures, removes and lists cameras here.
bool camera_manager::configure_camera(
  const std::string& camera_id, const std::string&, const std::string&,
  const std::vector<stream_config>&, std::string&, std::uint64_t)
{
  ++g_configure_calls;
  camera_info info;
  info.camera_id = camera_id;
  g_cameras[camera_id] = info;
  return true;
}

bool camera_manager::remove_camera(const std::string& camera_id)
{
  ++g_remove_calls;
  g_cameras.erase(camera_id);
  return true;
}

std::vector<camera_manager::camera_info> camera_manager::list_cameras() const
{
  std::vector<camera_manager::camera_info> result;
  for (const auto& [id, info] : g_cameras)
    result.push_back(info);
  return result;
}

// Edge import manager stub: config_subscriber only unblocks cameras while configuring them.
edge_import_manager& edge_import_manager::instance()
{
  static edge_import_manager manager;
  return manager;
}

edge_import_manager::~edge_import_manager() = default;

void edge_import_manager::block_camera(const std::string&) {}
void edge_import_manager::unblock_camera(const std::string&) {}
void edge_import_manager::cancel_for_camera(const std::string&) {}

int main()
{
  FakeCfgService service;
  int port = 0;
  grpc::ServerBuilder builder;
  builder.AddListeningPort(
    "127.0.0.1:0", grpc::InsecureServerCredentials(), &port);
  builder.RegisterService(&service);
  auto server = builder.BuildAndStart();
  if (!server || port == 0)
  {
    std::cerr << "failed to start fake CfgService\n";
    return 2;
  }

  setenv("DAPR_GRPC_PORT", std::to_string(port).c_str(), 1);
  setenv("DAPR_CFG_APP_ID", "vmscfg", 1);
  setenv("APP_ID", "test-node", 1);
  setenv("TAVMS_ROLE", "node", 1);

  camera_manager manager;
  cfg_client cfg;
  config_subscriber subscriber(manager, cfg, "orderpubsub");

  // 1. Explicit read_only admission stops running cameras and starts nothing new.
  service.admission_state = "read_only";
  service.admission_detail = "operator confirmation required";
  service.apply_status = "applied";
  service.apply_detail.clear();
  service.reset_counters();
  reset_cameras();
  add_running_camera("running-camera");
  subscriber.update_cameras({ "camera-a" }, "device-config-changed");
  check(!has_camera("running-camera"), "read_only stops a running camera");
  check(!has_camera("camera-a"), "read_only configures no camera on an addressed update");
  check(g_configure_calls == 0, "read_only never calls configure_camera");
  check(service.get_device_calls == 0, "read_only skips the update's device reads");
  check(service.media_mtx_calls == 0, "read_only skips the update's MediaMTX read");
  check(service.report_count() == 1, "read_only reports once");
  check(!service.has_success_report(), "read_only confirms no generation");
  check(service.last_report().error.find("read_only") != std::string::npos,
    "read_only reports the refusal reason");

  // 2. Any other non-admitted value is refused too (not just the old read_only string).
  service.admission_state = "pending-review";
  service.admission_detail = "unknown admission state";
  service.reset_counters();
  reset_cameras();
  add_running_camera("running-camera");
  subscriber.update_cameras({ "camera-a" }, "device-config-changed");
  check(!has_camera("running-camera") && !has_camera("camera-a"),
    "a non-admitted state is treated as a refusal");
  check(!service.has_success_report(), "a non-admitted state confirms no generation");
  check(service.last_report().error.find("pending-review") != std::string::npos,
    "a non-admitted state reports the actual state");

  // 3. Admitted admission without a valid applied copy is still a refusal.
  service.admission_state = "admitted";
  service.admission_detail.clear();
  service.apply_status = "unprovisioned";
  service.apply_detail = "no configuration copy has been applied";
  service.reset_counters();
  reset_cameras();
  add_running_camera("running-camera");
  subscriber.update_cameras({ "camera-a" }, "device-config-changed");
  check(!has_camera("running-camera") && g_configure_calls == 0,
    "unapplied configuration stops writers even when admission is admitted");
  check(!service.has_success_report(), "unapplied configuration confirms no generation");
  check(service.last_report().error.find("unprovisioned") != std::string::npos,
    "unapplied configuration reports its status");

  service.apply_status = "corrupt";
  service.apply_detail = "active configuration copy generation 1 is corrupt";
  service.reset_counters();
  reset_cameras();
  subscriber.update_cameras({ "camera-a" }, "device-config-changed");
  check(g_configure_calls == 0, "a corrupt applied copy configures no camera");
  check(!service.has_success_report(), "a corrupt applied copy confirms no generation");
  check(service.last_report().error.find("corrupt") != std::string::npos,
    "a corrupt applied copy reports its diagnostic detail");

  // 4. An unavailable local VmsCfg is not a refusal: running writers stay, new ones do not start,
  //    and no generation is confirmed.
  service.apply_status = "applied";
  service.apply_detail.clear();
  service.fail_admission = true;
  service.reset_counters();
  reset_cameras();
  add_running_camera("running-camera");
  subscriber.update_cameras({ "camera-a" }, "device-config-changed");
  check(has_camera("running-camera"), "unavailable admission keeps a running camera");
  check(!has_camera("camera-a") && g_configure_calls == 0,
    "unavailable admission starts no new camera");
  check(!service.has_success_report(), "unavailable admission confirms no generation");
  check(service.last_report().error.find("unavailable") != std::string::npos ||
        service.last_report().error.find("failed") != std::string::npos,
    "unavailable admission reports the local RPC failure");

  service.fail_admission = false;
  service.fail_apply_state = true;
  service.reset_counters();
  reset_cameras();
  add_running_camera("running-camera");
  subscriber.update_cameras({ "camera-a" }, "device-config-changed");
  check(has_camera("running-camera") && !has_camera("camera-a") && g_configure_calls == 0,
    "unavailable apply state keeps running writers and starts no new camera");
  check(!service.has_success_report(), "unavailable apply state confirms no generation");
  service.fail_apply_state = false;

  // 5. A generation read failure must not run the configure action.
  service.fail_generation = true;
  service.reset_counters();
  reset_cameras();
  add_running_camera("running-camera");
  subscriber.update_cameras({ "camera-a" }, "device-config-changed");
  check(has_camera("running-camera") && !has_camera("camera-a") && g_configure_calls == 0,
    "failed generation read does not configure cameras");
  check(!service.has_success_report(), "failed generation read confirms no generation");
  service.fail_generation = false;

  // 6. Explicit admitted + valid applied (local VmsCfg only; no Site needed) starts the writer.
  service.generation = 2;
  service.reset_counters();
  reset_cameras();
  subscriber.update_cameras({ "camera-a" }, "device-config-changed");
  check(has_camera("camera-a"), "admitted and applied starts a requested camera");
  check(service.has_success_report(), "admitted and applied confirms the generation");
  check(service.last_report().error.empty() && service.last_report().generation == 2,
    "successful reconcile confirms generation 2");

  // 7. Reload and resync share the same gate.
  service.admission_state = "read_only";
  service.reset_counters();
  g_configure_calls = 0;
  subscriber.resync_cameras("periodic");
  check(!has_camera("camera-a"), "read_only during resync stops the running camera");
  check(g_configure_calls == 0, "read_only resync configures no camera");
  check(service.list_devices_calls == 0, "read_only resync never lists cameras");
  check(!service.has_success_report(), "read_only resync confirms no generation");

  service.reset_counters();
  reset_cameras();
  add_running_camera("running-camera");
  subscriber.reload_cameras("startup");
  check(!has_camera("running-camera"), "read_only during reload stops the running camera");
  check(service.list_devices_calls == 0, "read_only reload never lists cameras");
  check(!service.has_success_report(), "read_only reload confirms no generation");

  server->Shutdown();
  if (g_failures != 0)
  {
    std::cerr << g_failures << " check(s) failed\n";
    return 1;
  }
  std::cout << "all checks passed\n";
  return 0;
}
