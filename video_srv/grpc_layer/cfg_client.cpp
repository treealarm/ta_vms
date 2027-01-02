#include "../../shared/cpp/dapr_auth.h"
#include "cfg_client.h"

#include <algorithm>
#include <cctype>
#include <cstdlib>
#include <format>
#include <utility>

#include <grpcpp/grpcpp.h>

#include "logger/logger.h"

namespace {
std::string require_env(const char* key)
{
  const char* value = std::getenv(key);
  if (!value || *value == '\0')
  {
    const char* app_id = std::getenv("APP_ID");
    throw std::runtime_error(std::format(
      "Required environment variable '{}' is not set (APP_ID={})",
      key, app_id ? app_id : "<not set>"));
  }
  return value;
}
}

cfg_client::cfg_client()
  : m_app_id(require_env("DAPR_CFG_APP_ID")),
    m_server_id(require_env("APP_ID")),
    m_channel(grpc::CreateChannel("127.0.0.1:" + require_env("DAPR_GRPC_PORT"), grpc::InsecureChannelCredentials())),
    m_stub(vms::cfg::CfgService::NewStub(m_channel))
{
}

bool cfg_client::is_node_process()
{
  const char* role = std::getenv("TAVMS_ROLE");
  if (!role)
    return false;
  std::string value(role);
  while (!value.empty() && std::isspace(static_cast<unsigned char>(value.back())))
    value.pop_back();
  std::size_t start = 0;
  while (start < value.size() && std::isspace(static_cast<unsigned char>(value[start])))
    ++start;
  value = value.substr(start);
  std::transform(value.begin(), value.end(), value.begin(),
    [](unsigned char c) { return static_cast<char>(std::tolower(c)); });
  return value == "node";
}

bool cfg_client::list_cameras(camera_list& result)
{
  if (m_server_id.empty())
  {
    logger::instance().error("APP_ID env var must be set before requesting video_srv cameras");
    return false;
  }

  std::string page_token;

  do
  {
    vms::cfg::ListDevicesRequest request;
    vms::cfg::ListDevicesResponse response;
    request.set_kind("camera");
    request.set_container_id(m_server_id);
    request.set_order_by("id");
    request.set_page_size(500);
    request.set_page_token(page_token);

    grpc::ClientContext context;
    dapr_auth::add_api_token(context);
    context.set_deadline(
      std::chrono::system_clock::now() + std::chrono::seconds(2)
    );
    context.AddMetadata("dapr-app-id", m_app_id);

    grpc::Status status = m_stub->ListDevices(&context, request, &response);

    if (!status.ok())
    {
      logger::instance().error(std::format(
        "ListDevices RPC via Dapr failed for app '{}': {}",
        m_app_id,
        status.error_message()));

      return false;
    }

    for (const auto& summary : response.devices())
    {
      // The summary already carries enabled; a disabled camera must not be expected to run, and a
      // GetDevice failure on it must never keep it alive.
      if (!summary.enabled())
        continue;

      vms::cfg::GetDeviceRequest device_request;
      vms::cfg::GetDeviceResponse device_response;
      device_request.set_id(summary.id());

      grpc::ClientContext device_context;
      dapr_auth::add_api_token(device_context);
      device_context.set_deadline(
        std::chrono::system_clock::now() + std::chrono::seconds(2)
      );
      device_context.AddMetadata("dapr-app-id", m_app_id);

      grpc::Status device_status = m_stub->GetDevice(&device_context, device_request, &device_response);
      if (!device_status.ok())
      {
        logger::instance().warning(std::format(
          "GetDevice RPC for camera '{}' failed: {}", summary.id(), device_status.error_message()));
        result.rpc_failed_ids.push_back(summary.id());
        continue;
      }
      if (!device_response.found() || !device_response.device().has_camera())
      {
        logger::instance().warning(std::format(
          "GetDevice RPC for camera '{}' returned no camera setup", summary.id()));
        continue;
      }

      result.entries.push_back(camera_entry{
        .setup = device_response.device().camera(),
        .enabled = summary.enabled(),
        .container_id = summary.container_id(),
        .config_revision = summary.config_revision(),
        .assignment_revision = device_response.device().camera().assignment_revision(),
        .runtime_version = summary.runtime_version(),
        .found = true,
      });
    }

    page_token = response.next_page_token();
  }
  while (!page_token.empty());

  return true;
}

bool cfg_client::list_camera_summaries(std::vector<camera_summary>& result)
{
  if (m_server_id.empty())
  {
    logger::instance().error("APP_ID env var must be set before requesting video_srv cameras");
    return false;
  }

  std::string page_token;

  do
  {
    vms::cfg::ListDevicesRequest request;
    vms::cfg::ListDevicesResponse response;
    request.set_kind("camera");
    request.set_container_id(m_server_id);
    request.set_order_by("id");
    request.set_page_size(500);
    request.set_page_token(page_token);

    grpc::ClientContext context;
    dapr_auth::add_api_token(context);
    context.set_deadline(std::chrono::system_clock::now() + std::chrono::seconds(2));
    context.AddMetadata("dapr-app-id", m_app_id);

    grpc::Status status = m_stub->ListDevices(&context, request, &response);
    if (!status.ok())
    {
      logger::instance().error(std::format(
        "ListDevices RPC via Dapr failed for app '{}': {}", m_app_id, status.error_message()));
      return false;
    }

    for (const auto& summary : response.devices())
    {
      result.push_back(camera_summary{
        .id = summary.id(),
        .enabled = summary.enabled(),
        .container_id = summary.container_id(),
        .config_revision = summary.config_revision(),
        .assignment_revision = summary.assignment_revision(),
        .runtime_version = summary.runtime_version(),
      });
    }

    page_token = response.next_page_token();
  }
  while (!page_token.empty());

  return true;
}

bool cfg_client::get_camera(const std::string& camera_id, camera_entry& entry, std::string& error)
{
  vms::cfg::GetDeviceRequest request;
  request.set_id(camera_id);

  vms::cfg::GetDeviceResponse response;
  grpc::ClientContext context;
  dapr_auth::add_api_token(context);
  context.set_deadline(std::chrono::system_clock::now() + std::chrono::seconds(2));
  context.AddMetadata("dapr-app-id", m_app_id);

  grpc::Status status = m_stub->GetDevice(&context, request, &response);
  if (!status.ok())
  {
    error = std::format(
      "GetDevice RPC for camera '{}' failed: {}", camera_id, status.error_message());
    return false;
  }

  entry = camera_entry{};
  if (!response.found() || !response.device().has_camera())
  {
    entry.found = false;
    return true;
  }

  const auto& device = response.device();
  entry = camera_entry{
    .setup = device.camera(),
    .enabled = device.summary().enabled(),
    .container_id = device.summary().container_id(),
    .config_revision = device.summary().config_revision(),
    .assignment_revision = device.camera().assignment_revision(),
    .runtime_version = device.summary().runtime_version(),
    .found = true,
  };
  return true;
}

bool cfg_client::get_node_config_generation(std::uint64_t& generation)
{
  vms::cfg::NodeConfigGenerationRequest request;
  vms::cfg::NodeConfigGeneration response;
  request.set_server_id(m_server_id);

  grpc::ClientContext context;
  dapr_auth::add_api_token(context);
  context.set_deadline(std::chrono::system_clock::now() + std::chrono::seconds(2));
  context.AddMetadata("dapr-app-id", m_app_id);

  const grpc::Status status = m_stub->GetNodeConfigGeneration(&context, request, &response);
  if (!status.ok())
  {
    logger::instance().debug(std::format(
      "GetNodeConfigGeneration RPC via Dapr failed for app '{}': {}", m_app_id, status.error_message()));
    return false;
  }
  generation = response.generation();
  return true;
}

node_write_gate_result cfg_client::check_node_write_gate()
{
  vms::cfg::NodeWriteAdmissionState admission;
  {
    grpc::ClientContext context;
    dapr_auth::add_api_token(context);
    context.set_deadline(std::chrono::system_clock::now() + std::chrono::seconds(2));
    context.AddMetadata("dapr-app-id", m_app_id);
    const grpc::Status status = m_stub->GetNodeWriteAdmission(&context, {}, &admission);
    if (!status.ok())
    {
      const std::string reason = std::format(
        "local VmsCfg GetNodeWriteAdmission RPC failed: {}", status.error_message());
      logger::instance().warning(std::format(
        "GetNodeWriteAdmission RPC via Dapr failed for app '{}': {}", m_app_id, status.error_message()));
      return {node_write_gate_state::unavailable, reason};
    }
  }
  if (admission.state() != "admitted")
  {
    std::string reason = std::format("node write admission is '{}'", admission.state());
    if (!admission.detail().empty())
      reason += ": " + admission.detail();
    return {node_write_gate_state::denied, std::move(reason)};
  }

  vms::cfg::NodeConfigApplyState apply_state;
  {
    grpc::ClientContext context;
    dapr_auth::add_api_token(context);
    context.set_deadline(std::chrono::system_clock::now() + std::chrono::seconds(2));
    context.AddMetadata("dapr-app-id", m_app_id);
    const grpc::Status status = m_stub->GetNodeConfigApplyState(&context, {}, &apply_state);
    if (!status.ok())
    {
      const std::string reason = std::format(
        "local VmsCfg GetNodeConfigApplyState RPC failed: {}", status.error_message());
      logger::instance().warning(std::format(
        "GetNodeConfigApplyState RPC via Dapr failed for app '{}': {}", m_app_id, status.error_message()));
      return {node_write_gate_state::unavailable, reason};
    }
  }
  if (apply_state.status() != "applied")
  {
    std::string reason = std::format("node configuration is '{}'", apply_state.status());
    if (!apply_state.detail().empty())
      reason += ": " + apply_state.detail();
    return {node_write_gate_state::denied, std::move(reason)};
  }
  return {node_write_gate_state::allowed, {}};
}

bool cfg_client::report_node_config_consumer(std::uint64_t generation, const std::string& error)
{
  vms::cfg::ReportNodeConfigConsumerRequest request;
  vms::cfg::OperationStatus response;
  request.set_server_id(m_server_id);
  request.set_consumer_id(m_server_id);
  request.set_generation(generation);
  request.set_error(error);

  grpc::ClientContext context;
  dapr_auth::add_api_token(context);
  context.set_deadline(std::chrono::system_clock::now() + std::chrono::seconds(2));
  context.AddMetadata("dapr-app-id", m_app_id);

  const grpc::Status status = m_stub->ReportNodeConfigConsumer(&context, request, &response);
  if (!status.ok())
  {
    logger::instance().warning(std::format(
      "ReportNodeConfigConsumer RPC via Dapr failed for app '{}': {}", m_app_id, status.error_message()));
    return false;
  }
  if (!response.success())
  {
    logger::instance().warning(std::format(
      "ReportNodeConfigConsumer was refused for '{}': {}", m_server_id, response.message()));
    return false;
  }
  return true;
}

bool cfg_client::admit_node_config_command(
  std::uint64_t required_generation,
  const std::vector<std::string>& consumer_ids,
  std::string& reason)
{
  vms::cfg::NodeConfigCommandAdmissionRequest request;
  request.set_server_id(m_server_id);
  request.set_required_generation(required_generation);
  for (const auto& consumer_id : consumer_ids)
  {
    if (!consumer_id.empty())
      request.add_consumer_ids(consumer_id);
  }

  vms::cfg::NodeConfigCommandAdmission response;
  grpc::ClientContext context;
  dapr_auth::add_api_token(context);
  context.set_deadline(std::chrono::system_clock::now() + std::chrono::seconds(2));
  context.AddMetadata("dapr-app-id", m_app_id);

  const grpc::Status status = m_stub->GetNodeConfigCommandAdmission(&context, request, &response);
  if (!status.ok())
  {
    reason = std::format(
      "local VmsCfg GetNodeConfigCommandAdmission RPC failed: {}", status.error_message());
    logger::instance().warning(std::format(
      "GetNodeConfigCommandAdmission RPC via Dapr failed for app '{}': {}",
      m_app_id, status.error_message()));
    return false;
  }
  if (!response.allowed())
  {
    reason = response.reason().empty()
      ? "node configuration command admission was denied"
      : response.reason();
    return false;
  }
  return true;
}

bool cfg_client::list_camera_assignment_stops(
  std::vector<vms::cfg::CameraAssignmentStopState>& stops)
{
  vms::cfg::CameraAssignmentStopList response;
  grpc::ClientContext context;
  dapr_auth::add_api_token(context);
  context.set_deadline(std::chrono::system_clock::now() + std::chrono::seconds(2));
  context.AddMetadata("dapr-app-id", m_app_id);

  const grpc::Status status = m_stub->ListCameraAssignmentStops(
    &context, google::protobuf::Empty(), &response);
  if (!status.ok())
  {
    logger::instance().debug(std::format(
      "ListCameraAssignmentStops RPC via Dapr failed for app '{}': {}",
      m_app_id, status.error_message()));
    return false;
  }
  stops.clear();
  stops.reserve(static_cast<std::size_t>(response.stops_size()));
  for (const auto& stop : response.stops())
    stops.push_back(stop);
  return true;
}

bool cfg_client::report_camera_assignment_stop(
  const std::string& move_id,
  const std::string& camera_id,
  std::uint64_t assignment_revision,
  const std::string& error)
{
  vms::cfg::ReportCameraAssignmentStopRequest request;
  vms::cfg::OperationStatus response;
  request.set_server_id(m_server_id);
  request.set_move_id(move_id);
  request.set_camera_id(camera_id);
  request.set_assignment_revision(assignment_revision);
  request.set_executor_id(m_server_id);
  request.set_error(error);

  grpc::ClientContext context;
  dapr_auth::add_api_token(context);
  context.set_deadline(std::chrono::system_clock::now() + std::chrono::seconds(2));
  context.AddMetadata("dapr-app-id", m_app_id);

  const grpc::Status status = m_stub->ReportCameraAssignmentStop(&context, request, &response);
  if (!status.ok())
  {
    logger::instance().warning(std::format(
      "ReportCameraAssignmentStop RPC via Dapr failed for app '{}': {}",
      m_app_id, status.error_message()));
    return false;
  }
  if (!response.success())
  {
    logger::instance().warning(std::format(
      "ReportCameraAssignmentStop was refused for '{}': {}", m_server_id, response.message()));
    return false;
  }
  return true;
}

bool cfg_client::list_camera_assignment_tails(
  std::vector<vms::cfg::CameraAssignmentTailState>& tails)
{
  vms::cfg::CameraAssignmentTailList response;
  grpc::ClientContext context;
  dapr_auth::add_api_token(context);
  context.set_deadline(std::chrono::system_clock::now() + std::chrono::seconds(2));
  context.AddMetadata("dapr-app-id", m_app_id);

  const grpc::Status status = m_stub->ListCameraAssignmentTails(
    &context, google::protobuf::Empty(), &response);
  if (!status.ok())
  {
    logger::instance().debug(std::format(
      "ListCameraAssignmentTails RPC via Dapr failed for app '{}': {}",
      m_app_id, status.error_message()));
    return false;
  }
  tails.clear();
  tails.reserve(static_cast<std::size_t>(response.tails_size()));
  for (const auto& tail : response.tails())
    tails.push_back(tail);
  return true;
}

bool cfg_client::report_camera_assignment_tail_drained(
  const std::string& camera_id,
  std::uint64_t assignment_revision)
{
  vms::cfg::ReportCameraAssignmentTailDrainedRequest request;
  vms::cfg::OperationStatus response;
  request.set_server_id(m_server_id);
  request.set_camera_id(camera_id);
  request.set_assignment_revision(assignment_revision);

  grpc::ClientContext context;
  dapr_auth::add_api_token(context);
  context.set_deadline(std::chrono::system_clock::now() + std::chrono::seconds(2));
  context.AddMetadata("dapr-app-id", m_app_id);

  const grpc::Status status = m_stub->ReportCameraAssignmentTailDrained(
    &context, request, &response);
  if (!status.ok())
  {
    logger::instance().warning(std::format(
      "ReportCameraAssignmentTailDrained RPC via Dapr failed for app '{}': {}",
      m_app_id, status.error_message()));
    return false;
  }
  if (!response.success())
  {
    logger::instance().warning(std::format(
      "ReportCameraAssignmentTailDrained was refused for '{}': {}",
      m_server_id, response.message()));
    return false;
  }
  return true;
}

bool cfg_client::list_device_purge_barriers(
  std::vector<vms::cfg::DevicePurgeBarrierState>& barriers)
{
  vms::cfg::DevicePurgeBarrierList response;
  grpc::ClientContext context;
  dapr_auth::add_api_token(context);
  context.set_deadline(std::chrono::system_clock::now() + std::chrono::seconds(2));
  context.AddMetadata("dapr-app-id", m_app_id);

  const grpc::Status status = m_stub->ListDevicePurgeBarriers(
    &context, google::protobuf::Empty(), &response);
  if (!status.ok())
  {
    logger::instance().debug(std::format(
      "ListDevicePurgeBarriers RPC via Dapr failed for app '{}': {}",
      m_app_id, status.error_message()));
    return false;
  }
  barriers.clear();
  barriers.reserve(static_cast<std::size_t>(response.barriers_size()));
  for (const auto& barrier : response.barriers())
    barriers.push_back(barrier);
  return true;
}

bool cfg_client::report_device_purge_stop(
  const std::string& device_id,
  const std::string& error)
{
  vms::cfg::ReportDevicePurgeStopRequest request;
  vms::cfg::OperationStatus response;
  request.set_server_id(m_server_id);
  request.set_device_id(device_id);
  request.set_executor_id(m_server_id);
  request.set_error(error);

  grpc::ClientContext context;
  dapr_auth::add_api_token(context);
  context.set_deadline(std::chrono::system_clock::now() + std::chrono::seconds(2));
  context.AddMetadata("dapr-app-id", m_app_id);

  const grpc::Status status = m_stub->ReportDevicePurgeStop(&context, request, &response);
  if (!status.ok())
  {
    logger::instance().warning(std::format(
      "ReportDevicePurgeStop RPC via Dapr failed for app '{}': {}",
      m_app_id, status.error_message()));
    return false;
  }
  if (!response.success())
  {
    logger::instance().warning(std::format(
      "ReportDevicePurgeStop was refused for '{}': {}", m_server_id, response.message()));
    return false;
  }
  return true;
}

bool cfg_client::get_own_node(std::string& fs_id, std::string& onvif_id)
{
  vms::cfg::ListMediaServersRequest request;
  vms::cfg::ListMediaServersResponse response;

  grpc::ClientContext context;
  dapr_auth::add_api_token(context);
  context.set_deadline(std::chrono::system_clock::now() + std::chrono::seconds(5));
  context.AddMetadata("dapr-app-id", m_app_id);

  grpc::Status status = m_stub->ListMediaServers(&context, request, &response);

  if (!status.ok())
  {
    logger::instance().error(std::format(
      "ListMediaServers RPC via Dapr failed for app '{}': {}",
      m_app_id, status.error_message()));
    return false;
  }

  for (const auto& server : response.servers())
  {
    if (server.server_id() == m_server_id)
    {
      if (server.fs_id().empty() || server.onvif_id().empty())
      {
        logger::instance().error(std::format(
          "Server '{}' has no {} configured in MEDIA_SERVER_PAIRS", m_server_id,
          server.fs_id().empty() ? "fs_id" : "onvif_id"));
        return false;
      }
      fs_id = server.fs_id();
      onvif_id = server.onvif_id();
      return true;
    }
  }

  logger::instance().error(std::format(
    "Server '{}' not found in ListMediaServers response — check MEDIA_SERVER_PAIRS in VmsCfg",
    m_server_id));
  return false;
}

bool cfg_client::list_media_mtx_servers(std::vector<vms::cfg::MediaMtxServer>& result)
{
  vms::cfg::ListMediaMtxServersRequest request;
  vms::cfg::ListMediaMtxServersResponse response;

  grpc::ClientContext context;
  dapr_auth::add_api_token(context);
  context.set_deadline(std::chrono::system_clock::now() + std::chrono::seconds(2));
  context.AddMetadata("dapr-app-id", m_app_id);

  grpc::Status status = m_stub->ListMediaMtxServers(&context, request, &response);

  if (!status.ok())
  {
    logger::instance().error(std::format(
      "ListMediaMtxServers RPC via Dapr failed for app '{}': {}",
      m_app_id,
      status.error_message()));
    return false;
  }

  result.reserve(response.servers_size());
  for (const auto& s : response.servers())
    result.push_back(s);

  return true;
}
