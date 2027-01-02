// Regression for the Node write gate and configuration-generation reconcile in video_srv
// (plan 47d §2-3): only explicit write admission and a valid applied configuration copy let
// cameras start, a new applied generation runs the full local reconcile before the consumer is
// acknowledged, a partial update only serves the already confirmed generation, and Node commands
// wait for the local media-server confirmation and the current assignment revision.
//
// The real cfg_client, config_subscriber and camera_control_service run against fake local
// CfgService/FsService gRPC servers; the camera manager, edge import manager and fs ingest state
// are lightweight stubs because this test checks admission and reconcile decisions, not media
// pipelines.

#include <algorithm>
#include <chrono>
#include <cstdlib>
#include <filesystem>
#include <format>
#include <functional>
#include <iostream>
#include <map>
#include <mutex>
#include <optional>
#include <string>
#include <vector>

#include <grpcpp/grpcpp.h>

#include "camera_manager.h"
#include "grpc_layer/camera_control_service.h"
#include "config_subscriber.h"
#include "edge_import/edge_import_manager.h"
#include "grpc_layer/fs_client.h"
#include "reader/archive_frame_jpeg_reader.h"
#include "vms_cfg.grpc.pb.h"
#include "vms_control.pb.h"
#include "vms_fs.grpc.pb.h"

namespace {

const char* const k_node_id = "test-node";
const char* const k_camera_a = "camera-a";
const char* const k_camera_b = "camera-b";
const char* const k_consumer_fs = "vmsfs";
const char* const k_consumer_analytics = "vmsanalytics";
const std::uint64_t k_assignment_revision = 7;

struct report_entry
{
  std::string consumer_id;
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
  bool fail_list_devices = false;
  bool fail_media_mtx = false;
  bool fail_stops = false;
  bool fail_purges = false;
  bool fail_command_admission = false;
  std::uint64_t generation = 1;
  std::map<std::string, std::uint64_t> camera_revisions;
  std::map<std::string, std::uint64_t> assignment_revisions;
  std::map<std::string, std::uint64_t> assignment_tails;
  std::vector<std::pair<std::string, std::uint64_t>> reported_tails;
  std::map<std::string, std::uint64_t> confirmations;
  std::vector<report_entry> reports;
  std::vector<std::string> events;
  std::map<std::string, std::vector<std::uint64_t>> device_requests;
  int get_device_calls = 0;
  int media_mtx_calls = 0;
  int list_devices_calls = 0;
  int admission_calls = 0;
  std::string bump_generation_on_device;
  std::uint64_t bumped_generation = 0;
  bool bump_done = false;

  void add_camera(const std::string& camera_id, std::uint64_t config_revision = 1,
    std::uint64_t assignment_revision = k_assignment_revision)
  {
    std::lock_guard lock(mutex);
    camera_revisions[camera_id] = config_revision;
    assignment_revisions[camera_id] = assignment_revision;
  }

  void set_assignment_revision(const std::string& camera_id, std::uint64_t revision)
  {
    std::lock_guard lock(mutex);
    assignment_revisions[camera_id] = revision;
  }

  void set_confirmation(const std::string& consumer_id, std::uint64_t value)
  {
    std::lock_guard lock(mutex);
    confirmations[consumer_id] = value;
  }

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
    response->set_server_id(k_node_id);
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
    reports.push_back({ request->consumer_id(), request->generation(), request->error() });
    events.push_back(std::format("report:{}:{}",
      request->generation(), request->error().empty() ? "ok" : "error"));
    confirmations[request->consumer_id()] = request->generation();
    response->set_success(true);
    return grpc::Status::OK;
  }

  grpc::Status GetNodeConfigCommandAdmission(
    grpc::ServerContext*, const vms::cfg::NodeConfigCommandAdmissionRequest* request,
    vms::cfg::NodeConfigCommandAdmission* response) override
  {
    std::lock_guard lock(mutex);
    ++admission_calls;
    if (fail_command_admission)
      return grpc::Status(grpc::StatusCode::UNAVAILABLE, "command admission rpc down");
    response->set_applied_generation(generation);
    if (generation < request->required_generation())
    {
      response->set_allowed(false);
      response->set_confirmed_generation(generation);
      response->set_reason(std::format(
        "node has applied generation {}, required {}",
        generation, request->required_generation()));
      return grpc::Status::OK;
    }
    for (const auto& consumer_id : request->consumer_ids())
    {
      const auto it = confirmations.find(consumer_id);
      const std::uint64_t confirmed = it == confirmations.end() ? 0 : it->second;
      if (confirmed < request->required_generation())
      {
        response->set_allowed(false);
        response->set_blocked_by(consumer_id);
        response->set_confirmed_generation(confirmed);
        response->set_reason(std::format(
          "consumer '{}' confirmed generation {}, required {}",
          consumer_id, confirmed, request->required_generation()));
        return grpc::Status::OK;
      }
    }
    response->set_allowed(true);
    response->set_confirmed_generation(request->required_generation());
    return grpc::Status::OK;
  }

  grpc::Status ListMediaMtxServers(
    grpc::ServerContext*, const vms::cfg::ListMediaMtxServersRequest*,
    vms::cfg::ListMediaMtxServersResponse*) override
  {
    std::lock_guard lock(mutex);
    ++media_mtx_calls;
    if (fail_media_mtx)
      return grpc::Status(grpc::StatusCode::UNAVAILABLE, "media mtx rpc down");
    return grpc::Status::OK;
  }

  grpc::Status ListDevices(
    grpc::ServerContext*, const vms::cfg::ListDevicesRequest*,
    vms::cfg::ListDevicesResponse* response) override
  {
    std::lock_guard lock(mutex);
    ++list_devices_calls;
    if (fail_list_devices)
      return grpc::Status(grpc::StatusCode::UNAVAILABLE, "list devices rpc down");
    for (const auto& [camera_id, revision] : camera_revisions)
    {
      auto* summary = response->add_devices();
      summary->set_id(camera_id);
      summary->set_enabled(true);
      summary->set_container_id(k_node_id);
      summary->set_config_revision(revision);
    }
    return grpc::Status::OK;
  }

  grpc::Status GetDevice(
    grpc::ServerContext*, const vms::cfg::GetDeviceRequest* request,
    vms::cfg::GetDeviceResponse* response) override
  {
    std::lock_guard lock(mutex);
    ++get_device_calls;
    const auto entry_generation = generation;
    events.push_back(std::format("get:{}@{}", request->id(), entry_generation));
    device_requests[request->id()].push_back(entry_generation);
    if (!bump_done && request->id() == bump_generation_on_device
        && bumped_generation > generation)
    {
      generation = bumped_generation;
      bump_done = true;
    }
    response->set_found(true);
    auto* device = response->mutable_device();
    device->mutable_summary()->set_enabled(true);
    device->mutable_summary()->set_container_id(k_node_id);
    device->mutable_summary()->set_config_revision(
      camera_revisions.count(request->id()) ? camera_revisions.at(request->id()) : 1);
    device->mutable_camera()->set_camera_id(request->id());
    device->mutable_camera()->set_server_id(k_node_id);
    device->mutable_camera()->set_assignment_revision(
      assignment_revisions.count(request->id()) ? assignment_revisions.at(request->id()) : 1);
    return grpc::Status::OK;
  }

  grpc::Status ListCameraAssignmentStops(
    grpc::ServerContext*, const google::protobuf::Empty*,
    vms::cfg::CameraAssignmentStopList*) override
  {
    std::lock_guard lock(mutex);
    if (fail_stops)
      return grpc::Status(grpc::StatusCode::UNAVAILABLE, "assignment stops rpc down");
    return grpc::Status::OK;
  }

  grpc::Status ListCameraAssignmentTails(
    grpc::ServerContext*, const google::protobuf::Empty*,
    vms::cfg::CameraAssignmentTailList* response) override
  {
    std::lock_guard lock(mutex);
    for (const auto& [camera_id, revision] : assignment_tails)
    {
      auto* tail = response->add_tails();
      tail->set_camera_id(camera_id);
      tail->set_assignment_revision(revision);
    }
    return grpc::Status::OK;
  }

  grpc::Status ReportCameraAssignmentTailDrained(
    grpc::ServerContext*, const vms::cfg::ReportCameraAssignmentTailDrainedRequest* request,
    vms::cfg::OperationStatus* response) override
  {
    std::lock_guard lock(mutex);
    reported_tails.emplace_back(request->camera_id(), request->assignment_revision());
    const auto it = assignment_tails.find(request->camera_id());
    if (it != assignment_tails.end() && it->second == request->assignment_revision())
      assignment_tails.erase(it);
    response->set_success(true);
    return grpc::Status::OK;
  }

  grpc::Status ListDevicePurgeBarriers(
    grpc::ServerContext*, const google::protobuf::Empty*,
    vms::cfg::DevicePurgeBarrierList*) override
  {
    std::lock_guard lock(mutex);
    if (fail_purges)
      return grpc::Status(grpc::StatusCode::UNAVAILABLE, "purge barriers rpc down");
    return grpc::Status::OK;
  }

  void reset_counters()
  {
    std::lock_guard lock(mutex);
    reports.clear();
    events.clear();
    device_requests.clear();
    get_device_calls = 0;
    media_mtx_calls = 0;
    list_devices_calls = 0;
    admission_calls = 0;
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

  std::vector<std::string> events_snapshot()
  {
    std::lock_guard lock(mutex);
    return events;
  }

  std::vector<std::uint64_t> device_generations(const std::string& camera_id)
  {
    std::lock_guard lock(mutex);
    const auto it = device_requests.find(camera_id);
    return it == device_requests.end() ? std::vector<std::uint64_t>{} : it->second;
  }
};

class FakeFsService final : public vms::fs::FsService::Service
{
public:
  mutable std::mutex mutex;
  int get_storage_calls = 0;

  grpc::Status GetCameraStorage(
    grpc::ServerContext*, const vms::fs::GetCameraStorageRequest* request,
    vms::fs::GetCameraStorageResponse* response) override
  {
    std::lock_guard lock(mutex);
    ++get_storage_calls;
    auto* storage = response->add_storages();
    storage->set_storage_id("storage-1");
    storage->set_root_path("/storage/" + request->camera_id());
    return grpc::Status::OK;
  }

  int calls()
  {
    std::lock_guard lock(mutex);
    return get_storage_calls;
  }
};

std::map<std::string, camera_manager::camera_info> g_cameras;
int g_configure_calls = 0;
int g_remove_calls = 0;
int g_set_state_calls = 0;
int g_edge_import_starts = 0;
std::string g_fail_configure_camera;

void reset_cameras()
{
  g_cameras.clear();
  g_configure_calls = 0;
  g_remove_calls = 0;
  g_set_state_calls = 0;
  g_edge_import_starts = 0;
  g_fail_configure_camera.clear();
}

void add_running_camera(const std::string& camera_id,
  recording_policy_mode mode = recording_policy_mode::off)
{
  camera_manager::camera_info info;
  info.camera_id = camera_id;
  info.recording_policy = mode;
  g_cameras[camera_id] = info;
}

bool has_camera(const std::string& camera_id)
{
  return g_cameras.count(camera_id) > 0;
}

bool is_recording(const std::string& camera_id)
{
  const auto it = g_cameras.find(camera_id);
  return it != g_cameras.end() && it->second.recording_policy == recording_policy_mode::continuous;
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

bool contains(const std::vector<std::string>& values, const std::string& value)
{
  return std::find(values.begin(), values.end(), value) != values.end();
}

bool has_generation(const std::vector<std::uint64_t>& values, std::uint64_t generation)
{
  return std::find(values.begin(), values.end(), generation) != values.end();
}

}  // namespace

// Minimal camera manager stub: the test checks admission, reconcile and state updates here.
bool camera_manager::configure_camera(
  const std::string& camera_id, const std::string&, const std::string&,
  const std::vector<stream_config>&, std::string& error, std::uint64_t)
{
  ++g_configure_calls;
  if (camera_id == g_fail_configure_camera)
  {
    error = "stream failed to start";
    return false;
  }
  auto it = g_cameras.find(camera_id);
  if (it == g_cameras.end())
  {
    camera_info info;
    info.camera_id = camera_id;
    g_cameras[camera_id] = info;
  }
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

bool camera_manager::set_camera_state(
  const std::string& camera_id,
  const std::string&,
  const std::optional<recording_policy_spec>& policy,
  const std::optional<recording_decision_version>&,
  std::optional<bool>,
  std::uint64_t,
  std::string& error)
{
  ++g_set_state_calls;
  auto it = g_cameras.find(camera_id);
  if (it == g_cameras.end())
  {
    error = "camera not found: " + camera_id;
    return false;
  }
  if (policy.has_value())
    it->second.recording_policy = policy->mode;
  return true;
}

bool camera_manager::add_camera(
  const std::string&, const std::string&, const std::string&, const std::string&,
  const recording_policy_spec&, bool, std::string&) { return true; }

bool camera_manager::stop_recording(const std::string&, std::string&) { return true; }

std::optional<camera_manager::camera_info> camera_manager::get_camera_state(
  const std::string& camera_id, std::string& error)
{
  const auto it = g_cameras.find(camera_id);
  if (it == g_cameras.end())
  {
    error = "camera not found";
    return std::nullopt;
  }
  return it->second;
}

bool camera_manager::ensure_web_rtc(
  const std::string&, const std::string&, std::string&) { return true; }

bool camera_manager::ensure_analytics_push(
  const std::string&, const std::string&, const std::string&, uint32_t, std::string&) { return true; }

bool camera_manager::stop_analytics_push(
  const std::string&, const std::string&, std::string&) { return true; }

std::vector<std::shared_ptr<cam_stream>> camera_manager::webrtc_streams_snapshot() const { return {}; }
void camera_manager::stop_all() {}
void camera_manager::close_segments_on_source_loss() {}
std::vector<camera_manager::stream_state> camera_manager::list_stream_states() const { return {}; }

// Edge import manager stub: the test checks whether a command reaches start().
edge_import_manager& edge_import_manager::instance()
{
  static edge_import_manager manager;
  return manager;
}

edge_import_manager::~edge_import_manager() = default;

std::optional<edge_import_status> edge_import_manager::start(
  edge_import_settings settings, std::string&)
{
  ++g_edge_import_starts;
  edge_import_status status;
  status.job_id = "job-1";
  status.camera_id = settings.camera_id;
  status.stream_name = settings.stream_name;
  status.state = edge_import_state::running;
  status.start_ts = settings.start_ts;
  status.end_ts = settings.end_ts;
  status.position = settings.start_ts;
  return status;
}

std::optional<edge_import_status> edge_import_manager::get(const std::string&) const
{
  return std::nullopt;
}

bool edge_import_manager::cancel(const std::string&) { return false; }

std::vector<edge_import_status> edge_import_manager::list(const std::string&) const { return {}; }

void edge_import_manager::block_camera(const std::string&) {}
void edge_import_manager::unblock_camera(const std::string&) {}
void edge_import_manager::cancel_for_camera(const std::string&) {}
bool edge_import_manager::wait_for_camera_workers(
  const std::string&, std::chrono::milliseconds) { return true; }

// Archive JPEG reader stub: this test never decodes a frame.
sync_packet_transcoder::sync_packet_transcoder(codec_config) {}
sync_packet_transcoder::~sync_packet_transcoder() {}
void sync_packet_transcoder::close() {}
std::shared_ptr<media_packet> sync_packet_transcoder::transcode_packet(
  const std::shared_ptr<media_packet>&) { return nullptr; }

archive_frame_jpeg_reader::archive_frame_jpeg_reader() : m_packet_transcoder({}) {}
bool archive_frame_jpeg_reader::read_frame_at(
  const std::string&, int64_t, std::vector<uint8_t>& jpeg_frame, std::string& error)
{
  jpeg_frame.clear();
  error = "not used in this test";
  return false;
}

int main()
{
  FakeCfgService service;
  FakeFsService fs_service;
  int port = 0;
  grpc::ServerBuilder builder;
  builder.AddListeningPort(
    "127.0.0.1:0", grpc::InsecureServerCredentials(), &port);
  builder.RegisterService(&service);
  builder.RegisterService(&fs_service);
  auto server = builder.BuildAndStart();
  if (!server || port == 0)
  {
    std::cerr << "failed to start fake CfgService\n";
    return 2;
  }

  const auto storage_base =
    std::filesystem::temp_directory_path() / std::format("ta-vms-node-write-gate-{}", port);
  std::filesystem::remove_all(storage_base);
  std::filesystem::create_directories(storage_base);
  const std::string storage_base_string = storage_base.string();

  setenv("DAPR_GRPC_PORT", std::to_string(port).c_str(), 1);
  setenv("DAPR_CFG_APP_ID", "vmscfg", 1);
  setenv("APP_ID", k_node_id, 1);
  setenv("TAVMS_ROLE", "node", 1);
  setenv("VMS_STORAGE_BASE_PATH", storage_base_string.c_str(), 1);
  fs_client::set_fs_app_id("test-fs");

  camera_manager manager;
  cfg_client cfg;
  camera_control_service control(manager, cfg);
  config_subscriber subscriber(manager, cfg, "orderpubsub");

  // 1. Explicit read_only admission stops running cameras and starts nothing new.
  service.admission_state = "read_only";
  service.admission_detail = "operator confirmation required";
  service.apply_status = "applied";
  service.apply_detail.clear();
  service.reset_counters();
  reset_cameras();
  add_running_camera("running-camera");
  subscriber.update_cameras({ k_camera_a }, "device-config-changed");
  check(!has_camera("running-camera"), "read_only stops a running camera");
  check(!has_camera(k_camera_a), "read_only configures no camera on an addressed update");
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
  subscriber.update_cameras({ k_camera_a }, "device-config-changed");
  check(!has_camera("running-camera") && !has_camera(k_camera_a),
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
  subscriber.update_cameras({ k_camera_a }, "device-config-changed");
  check(!has_camera("running-camera") && g_configure_calls == 0,
    "unapplied configuration stops writers even when admission is admitted");
  check(!service.has_success_report(), "unapplied configuration confirms no generation");
  check(service.last_report().error.find("unprovisioned") != std::string::npos,
    "unapplied configuration reports its status");

  service.apply_status = "corrupt";
  service.apply_detail = "active configuration copy generation 1 is corrupt";
  service.reset_counters();
  reset_cameras();
  subscriber.update_cameras({ k_camera_a }, "device-config-changed");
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
  subscriber.update_cameras({ k_camera_a }, "device-config-changed");
  check(has_camera("running-camera"), "unavailable admission keeps a running camera");
  check(!has_camera(k_camera_a) && g_configure_calls == 0,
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
  subscriber.update_cameras({ k_camera_a }, "device-config-changed");
  check(has_camera("running-camera") && !has_camera(k_camera_a) && g_configure_calls == 0,
    "unavailable apply state keeps running writers and starts no new camera");
  check(!service.has_success_report(), "unavailable apply state confirms no generation");
  service.fail_apply_state = false;

  // 5. A generation read failure must not run the configure action.
  service.fail_generation = true;
  service.reset_counters();
  reset_cameras();
  add_running_camera("running-camera");
  subscriber.update_cameras({ k_camera_a }, "device-config-changed");
  check(has_camera("running-camera") && !has_camera(k_camera_a) && g_configure_calls == 0,
    "failed generation read does not configure cameras");
  check(!service.has_success_report(), "failed generation read confirms no generation");
  service.fail_generation = false;

  // 6. Explicit admitted + valid applied (local VmsCfg only; no Site needed) starts the writer.
  service.generation = 2;
  service.add_camera(k_camera_a);
  service.reset_counters();
  reset_cameras();
  subscriber.update_cameras({ k_camera_a }, "device-config-changed");
  check(has_camera(k_camera_a), "admitted and applied starts a requested camera");
  check(service.has_success_report(), "admitted and applied confirms the generation");
  check(service.last_report().error.empty() && service.last_report().generation == 2,
    "successful reconcile confirms generation 2");

  // 7. Reload and resync share the same gate.
  service.admission_state = "read_only";
  service.reset_counters();
  g_configure_calls = 0;
  subscriber.resync_cameras("periodic");
  check(!has_camera(k_camera_a), "read_only during resync stops the running camera");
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

  // 8. A new generation runs the full local reconcile before ack: an addressed update for A
  //    still reads and configures B (even with unchanged config_revision), and drops the cached
  //    fs_client storage assignments. The partial action stays for the already confirmed one.
  service.admission_state = "admitted";
  service.admission_detail.clear();
  service.apply_status = "applied";
  service.generation = 3;
  service.add_camera(k_camera_a);
  service.add_camera(k_camera_b);
  service.set_confirmation(k_node_id, 2);
  service.reset_counters();
  reset_cameras();

  auto& fs = fs_client::instance();
  fs.get_camera_storages("cache-probe");
  const int storage_calls_before = fs_service.calls();
  fs.get_camera_storages("cache-probe");
  check(fs_service.calls() == storage_calls_before,
    "fs_client storage assignment cache answers a second lookup locally");

  subscriber.update_cameras({ k_camera_a }, "device-config-changed");
  check(has_camera(k_camera_a) && has_camera(k_camera_b),
    "an addressed update on a new generation reconciles the whole local slice");
  check(service.list_devices_calls > 0 && service.media_mtx_calls > 0,
    "new generation uses the full local reload path");
  const auto events_gen3 = service.events_snapshot();
  check(contains(events_gen3, "get:camera-a@3") && contains(events_gen3, "get:camera-b@3"),
    "the full reconcile reads both addressed and skipped cameras before ack");
  check(!events_gen3.empty() && events_gen3.back() == "report:3:ok",
    "the generation is acknowledged only after both cameras were read");
  check(service.last_report().generation == 3 && service.last_report().error.empty(),
    "the new generation is confirmed after the full reconcile");
  fs.get_camera_storages("cache-probe");
  check(fs_service.calls() == storage_calls_before + 1,
    "a new generation drops cached fs_client storage assignments");

  service.reset_counters();
  subscriber.update_cameras({ k_camera_a }, "device-config-changed");
  check(service.list_devices_calls == 0 && service.get_device_calls == 1,
    "the already confirmed generation keeps the partial addressed path");
  check(service.device_generations(k_camera_a).size() == 1
        && service.device_generations(k_camera_b).empty(),
    "the partial path reads only the addressed camera");
  check(service.last_report().generation == 3 && service.last_report().error.empty(),
    "the partial path confirms the same generation");

  // 9. A generation move during the reconcile repeats the full reconcile, not the partial
  //    operation, and acknowledges only the later generation after both cameras are read.
  service.generation = 4;
  service.bump_generation_on_device = k_camera_b;
  service.bumped_generation = 5;
  service.bump_done = false;
  service.reset_counters();
  reset_cameras();
  subscriber.update_cameras({ k_camera_a }, "device-config-changed");
  const auto events_gen5 = service.events_snapshot();
  check(service.report_count() == 1 && service.last_report().generation == 5
        && service.last_report().error.empty(),
    "ack waits for the generation that moved during the read");
  check(!contains(events_gen5, "report:4:ok"),
    "the superseded generation is never acknowledged");
  check(service.device_generations(k_camera_a).size() == 2
        && service.device_generations(k_camera_b).size() == 2,
    "the moved generation repeats the full read of both cameras");
  check(contains(events_gen5, "get:camera-a@5") && contains(events_gen5, "get:camera-b@5"),
    "both cameras are read again at the final generation");
  check(has_generation(service.device_generations(k_camera_a), 5)
        && has_generation(service.device_generations(k_camera_b), 5),
    "the final generation re-reads addressed and skipped cameras");
  check(!events_gen5.empty() && events_gen5.back() == "report:5:ok",
    "the final generation is acknowledged after the repeated full reconcile");

  // 10. A read error in the stop or purge barrier lists must not acknowledge the generation.
  service.bump_generation_on_device.clear();
  service.bump_done = false;
  service.generation = 6;
  service.fail_stops = true;
  service.reset_counters();
  subscriber.update_cameras({ k_camera_a }, "device-config-changed");
  check(service.last_report().generation == 5 && !service.last_report().error.empty(),
    "a stop-list read failure keeps the previous confirmed generation with the error");
  check(service.last_report().error.find("assignment stops") != std::string::npos,
    "the stop-list read failure is reported as the cause");
  service.fail_stops = false;

  service.generation = 7;
  service.fail_purges = true;
  service.reset_counters();
  subscriber.update_cameras({ k_camera_a }, "device-config-changed");
  check(service.last_report().generation == 5 && !service.last_report().error.empty(),
    "a purge-list read failure also blocks the acknowledgement");
  check(service.last_report().error.find("purge barriers") != std::string::npos,
    "the purge-list read failure is reported as the cause");
  service.fail_purges = false;

  service.generation = 7;
  service.fail_media_mtx = true;
  service.reset_counters();
  subscriber.update_cameras({ k_camera_a }, "device-config-changed");
  check(service.last_report().generation == 5 && !service.last_report().error.empty(),
    "a MediaMTX configuration read failure blocks the acknowledgement");
  service.fail_media_mtx = false;

  service.fail_list_devices = true;
  service.reset_counters();
  subscriber.update_cameras({ k_camera_a }, "device-config-changed");
  check(service.last_report().generation == 5 && !service.last_report().error.empty(),
    "a camera list read failure blocks the acknowledgement");
  service.fail_list_devices = false;

  // 11. An execution error of one camera is reported at the confirmed generation, unlike a
  //     configuration read failure; a later clean reconcile clears the execution error.
  service.generation = 8;
  service.add_camera(k_camera_a);
  service.add_camera(k_camera_b);
  service.reset_counters();
  reset_cameras();
  g_fail_configure_camera = k_camera_b;
  subscriber.update_cameras({ k_camera_a }, "device-config-changed");
  check(service.last_report().generation == 8,
    "one camera failing to configure still confirms the read generation");
  check(service.last_report().error.find("failed to configure") != std::string::npos,
    "the per-camera execution failure is attached as the error");
  check(has_camera(k_camera_a) && !has_camera(k_camera_b),
    "the healthy camera starts while the failed one is reported");
  g_fail_configure_camera.clear();

  service.reset_counters();
  subscriber.update_cameras({ k_camera_a }, "device-config-changed");
  check(service.last_report().generation == 8 && service.last_report().error.empty(),
    "a clean reconcile of the same generation clears the execution error");

  // 12. Real commands (not admission probes) are blocked while the media-server consumer lags,
  //     and pass after the reconcile; the current assignment revision comes from local cfg and
  //     unrelated lagging consumer groups do not block the command.
  service.generation = 9;
  service.add_camera(k_camera_a, 1, k_assignment_revision);
  service.add_camera(k_camera_b, 1, k_assignment_revision);
  service.set_confirmation(k_node_id, 8);
  service.set_confirmation(k_consumer_fs, 9);
  service.set_confirmation(k_consumer_analytics, 8);
  service.reset_counters();
  reset_cameras();
  add_running_camera(k_camera_a);
  add_running_camera(k_camera_b, recording_policy_mode::continuous);

  grpc::ServerContext command_context;
  vms::control::CameraState state;
  state.set_camera_id(k_camera_a);
  state.set_stream_name("main");
  state.set_recording_mode(vms::cfg::RECORDING_CONTINUOUS);
  state.set_assignment_revision(k_assignment_revision);
  state.set_required_generation(9);
  vms::control::OperationStatus state_status;
  control.SetCameraState(&command_context, &state, &state_status);
  check(!state_status.success(), "SetCameraState is blocked while the media consumer lags");
  check(state_status.message().find("confirmed generation") != std::string::npos,
    "the blocked state command reports the lagging consumer");
  check(g_set_state_calls == 0, "the blocked state command does not reach the camera manager");
  check(is_recording(k_camera_b), "another camera keeps recording while the command is blocked");

  vms::control::EdgeImportRequest import;
  import.set_camera_id(k_camera_a);
  import.set_stream_name("main");
  import.set_replay_uri("rtsp://127.0.0.1/replay");
  import.set_start_unix_ms(1000000);
  import.set_end_unix_ms(1060000);
  import.set_recording_start_unix_ms(1000000);
  import.set_assignment_revision(k_assignment_revision);
  import.set_required_generation(9);
  vms::control::EdgeImportJob job;
  const auto blocked_import = control.StartEdgeImport(&command_context, &import, &job);
  check(blocked_import.error_code() == grpc::StatusCode::FAILED_PRECONDITION,
    "StartEdgeImport is blocked while the media consumer lags");
  check(g_edge_import_starts == 0, "the blocked import does not reach the import manager");
  check(is_recording(k_camera_b), "another camera keeps recording while the import is blocked");

  subscriber.reload_cameras("command-reconcile");
  check(service.last_report().generation == 9 && service.last_report().error.empty(),
    "the reconcile confirms the generation the command waits for");

  state.set_assignment_revision(0);
  vms::control::OperationStatus stale_zero_status;
  control.SetCameraState(&command_context, &state, &stale_zero_status);
  check(!stale_zero_status.success() && stale_zero_status.message().find("assignment_revision") != std::string::npos,
    "a zero assignment revision is refused even when the generation is confirmed");
  state.set_assignment_revision(k_assignment_revision - 1);
  vms::control::OperationStatus stale_status;
  control.SetCameraState(&command_context, &state, &stale_status);
  check(!stale_status.success() && stale_status.message().find("stale assignment revision") != std::string::npos,
    "a stale assignment revision is refused from the local applied configuration");
  check(g_set_state_calls == 0, "rejected revisions do not reach the camera manager");

  state.set_assignment_revision(k_assignment_revision);
  vms::control::OperationStatus allowed_status;
  control.SetCameraState(&command_context, &state, &allowed_status);
  check(allowed_status.success() && g_set_state_calls == 1,
    "the real state command passes after the media consumer reconciles");
  check(is_recording(k_camera_a) && is_recording(k_camera_b),
    "the accepted command records the addressed camera while the other keeps recording");

  const auto allowed_import = control.StartEdgeImport(&command_context, &import, &job);
  check(allowed_import.ok() && g_edge_import_starts == 1,
    "the real edge import passes after the media consumer reconciles");
  check(is_recording(k_camera_b), "the unrelated camera keeps recording after the accepted import");

  service.set_assignment_revision(k_camera_a, 0);
  state.set_assignment_revision(0);
  vms::control::OperationStatus no_current_revision;
  control.SetCameraState(&command_context, &state, &no_current_revision);
  check(!no_current_revision.success()
        && no_current_revision.message().find("no current assignment revision") != std::string::npos,
    "a camera with no current assignment revision in local configuration is refused");

  // A recorded previous local revision with an empty ingest queue is confirmed drained by the
  // media server's reconcile, closing the old fact admission for the next slice.
  {
    std::lock_guard lock(service.mutex);
    service.assignment_tails[k_camera_a] = k_assignment_revision - 1;
    service.reported_tails.clear();
  }
  subscriber.reload_cameras("tail-drain");
  {
    std::lock_guard lock(service.mutex);
    check(service.assignment_tails.find(k_camera_a) == service.assignment_tails.end(),
      "drained assignment tail is removed from the local admission list");
    check(service.reported_tails.size() == 1
          && service.reported_tails.front().first == k_camera_a
          && service.reported_tails.front().second == k_assignment_revision - 1,
      "reconcile reports the drained previous local revision");
  }

  server->Shutdown();
  std::filesystem::remove_all(storage_base);
  if (g_failures != 0)
  {
    std::cerr << g_failures << " check(s) failed\n";
    return 1;
  }
  std::cout << "all checks passed\n";
  return 0;
}
