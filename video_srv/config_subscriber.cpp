#include "../shared/cpp/dapr_auth.h"
#include "config_subscriber.h"

#include <optional>
#include <map>

#include "edge_import/edge_import_manager.h"
#include "grpc_layer/fs_client.h"
#include "interfaces/web_rtc_utils.h"
#include "vms_cfg.pb.h"

#include <algorithm>
#include <cctype>
#include <cstdlib>
#include <format>
#include <unordered_set>

#include <nlohmann/json.hpp>

#include "grpc_layer/proto_mapper.h"
#include "logger/logger.h"

namespace {

std::string read_string(const nlohmann::json& object, const char* key)
{
  const auto it = object.find(key);
  return it != object.end() && it->is_string() ? it->get<std::string>() : std::string{};
}

std::vector<std::string> read_string_array(const nlohmann::json& object, const char* key)
{
  std::vector<std::string> values;
  const auto it = object.find(key);
  if (it == object.end() || !it->is_array())
    return values;

  for (const auto& value : *it)
  {
    if (value.is_string())
      values.push_back(value.get<std::string>());
  }
  return values;
}

// Dapr unwraps the CloudEvent envelope, so the data field holds the object VmsCfg published.
bool parse_event(const dapr::proto::runtime::v1::TopicEventRequest* request,
  nlohmann::json& result)
{
  result = nlohmann::json::parse(request->data(), nullptr, false);
  if (result.is_discarded() || !result.is_object())
  {
    logger::instance().warning(std::format(
      "config_subscriber: dropping malformed '{}' message", request->topic()));
    return false;
  }
  return true;
}

}  // namespace

config_subscriber::config_subscriber(
  camera_manager& cameras, cfg_client& cfg, std::string pubsub_name,
  state_store_client* status_store)
  : m_cameras(cameras)
  , m_cfg(cfg)
  , m_pubsub_name(std::move(pubsub_name))
  , m_status_store(status_store)
{}

config_subscriber::~config_subscriber()
{
  stop_periodic_resync();
}

grpc::Status config_subscriber::ListTopicSubscriptions(
  grpc::ServerContext* context,
  const google::protobuf::Empty* /*request*/,
  dapr::proto::runtime::v1::ListTopicSubscriptionsResponse* response)
{
  // Dapr does not attach APP_API_TOKEN to this discovery callback (it does to the event
  // deliveries themselves, where OnTopicEvent still enforces it); rejecting it here leaves the
  // sidecar with no subscriptions at all when the deployment sets app tokens.
  (void)context;
  for (const char* topic : {k_device_topic, k_runtime_topic, k_storage_topic, k_camera_storage_topic})
  {
    auto* sub = response->add_subscriptions();
    sub->set_pubsub_name(m_pubsub_name);
    sub->set_topic(topic);
  }
  return grpc::Status::OK;
}

grpc::Status config_subscriber::OnTopicEvent(
  grpc::ServerContext* context,
  const dapr::proto::runtime::v1::TopicEventRequest* request,
  dapr::proto::runtime::v1::TopicEventResponse* response)
{
  if (auto denied = dapr_auth::check_app_token(context); !denied.ok()) return denied;
  response->set_status(dapr::proto::runtime::v1::TopicEventResponse::SUCCESS);

  if (request->topic() == k_storage_topic || request->topic() == k_camera_storage_topic)
  {
    // Nothing to filter on and nothing to reload: the storage answers are simply no longer
    // trustworthy, and the next segment will ask again. camera-storage-changed names one camera
    // but the cache is tiny and clearing it drops every camera's next lookup together.
    logger::instance().info(std::format(
      "config_subscriber: {} changed, dropping cached storage assignments",
      request->topic() == k_camera_storage_topic ? "camera storage" : "storage configuration"));
    fs_client::instance().invalidate_storage_cache();
    return grpc::Status::OK;
  }

  nlohmann::json event;
  if (!parse_event(request, event))
    return grpc::Status::OK;

  if (request->topic() == k_device_topic)
  {
    const std::string kind = read_string(event, "kind");
    if (!kind.empty() && kind != "camera")
      return grpc::Status::OK;

    const auto container_ids = read_string_array(event, "container_ids");
    if (!container_ids.empty()
        && std::find(container_ids.begin(), container_ids.end(), m_cfg.server_id())
             == container_ids.end())
      return grpc::Status::OK;

    const auto device_ids = read_string_array(event, "device_ids");
    if (device_ids.empty())
      reload_cameras("device-config-changed");
    else
      update_cameras(device_ids, "device-config-changed");
    return grpc::Status::OK;
  }

  if (request->topic() == k_runtime_topic)
  {
    const std::string server_id = read_string(event, "server_id");
    if (!server_id.empty() && server_id != m_cfg.server_id())
      return grpc::Status::OK;

    const auto camera_ids = read_string_array(event, "camera_ids");
    if (camera_ids.empty())
      reload_cameras("camera-runtime-changed");
    else
      update_cameras(camera_ids, "camera-runtime-changed");
    return grpc::Status::OK;
  }

  return grpc::Status::OK;
}

std::optional<config_subscriber::mtx_publish_map> config_subscriber::build_media_mtx_publish_map()
{
  std::vector<vms::cfg::MediaMtxServer> mtx_servers;
  if (!m_cfg.list_media_mtx_servers(mtx_servers))
    return std::nullopt;

  mtx_publish_map result;
  for (const auto& s : mtx_servers)
  {
    const auto base = "rtsp://" + s.host() + ":" + std::to_string(s.rtsp_port());
    std::string audience_reason;
    if (s.external())
      audience_reason = "external MediaMTX server";
    else if (s.shared_across_sites())
      audience_reason = "shared MediaMTX server API does not isolate stores";
    else if (s.api_port() <= 0)
      audience_reason = "no MediaMTX Control API";
    result[s.id()] = webrtc_publish_config{
      .rtsp_push_url = webrtc_rtsp_detail::with_userinfo(base, s.publish_user(), s.publish_pass()),
      .transcode_hevc = s.transcode_hevc(),
      .path_prefix = s.site_prefix(),
      .audience_unavailable_reason = std::move(audience_reason),
    };
  }
  return result;
}

bool config_subscriber::configure_entry(
  const camera_entry& entry,
  const mtx_publish_map& mtx_publish_by_id,
  std::string& error)
{
  const auto& c = entry.setup;
  const std::string user = c.has_cred() ? c.cred().user() : "";
  const std::string pass = c.has_cred() ? c.cred().pass() : "";

  // VmsCfg resolves the destination as explicit override -> node default -> none and carries the
  // answer in effective_media_mtx_server_id. An empty effective id with no explicit override is a
  // confirmed absence of assignment: publish stays empty and nothing is published. A named server
  // that is not in the successfully fetched server list is a read inconsistency, not a removal —
  // fail the entry so the current push target is kept.
  webrtc_publish_config publish;
  const bool has_effective = c.has_effective_media_mtx_server_id()
    && !c.effective_media_mtx_server_id().empty();
  const bool has_explicit = c.has_media_mtx_server_id()
    && !c.media_mtx_server_id().empty();
  if (has_effective)
  {
    const auto& server_id = c.effective_media_mtx_server_id();
    auto it = mtx_publish_by_id.find(server_id);
    if (it == mtx_publish_by_id.end())
    {
      error = std::format("assigned MediaMTX server '{}' is not in the listed servers", server_id);
      return false;
    }
    publish = it->second;
  }
  else if (has_explicit)
  {
    error = std::format(
      "MediaMTX server '{}' could not be resolved from the listed servers",
      c.media_mtx_server_id());
    return false;
  }

  std::vector<camera_manager::stream_config> streams;
  for (int i = 0; i < c.streams_size(); ++i)
  {
    const auto& s = c.streams(i);
    if (s.has_disabled() && s.disabled())
      continue;
    streams.push_back({
      .stream_name          = s.stream_name(),
      .profile_token        = s.profile_token(),
      .rtsp_url             = proto_mapper::resolve_stream_path(s, c),
      .policy               = proto_mapper::recording_policy_for_stream(s),
      .decision_version     = recording_decision_version{
        .assignment_revision = s.recording_decision_version().assignment_revision(),
        .generation          = s.recording_decision_version().generation(),
        .runtime_counter     = s.recording_decision_version().runtime_counter(),
      },
      .web_rtc              = s.web_rtc(),
      .webrtc              = publish,
    });
  }

  edge_import_manager::instance().unblock_camera(c.camera_id());
  return m_cameras.configure_camera(
    c.camera_id(), user, pass, streams, error, entry.assignment_revision);
}

void config_subscriber::remove_camera_locked(
  const std::string& camera_id, std::string_view why, int& removed)
{
  if (m_cameras.remove_camera(camera_id))
  {
    ++removed;
    logger::instance().info(std::format(
      "config_subscriber: removing camera '{}' ({})", camera_id, why));
  }
  m_revisions.erase(camera_id);
  m_runtime_versions.erase(camera_id);
}

void config_subscriber::initialize_generation()
{
  if (!cfg_client::is_node_process())
    return;
  std::uint64_t generation = 0;
  if (m_cfg.get_node_config_generation(generation))
  {
    logger::instance().info(std::format(
      "config_subscriber: startup applied configuration generation {}", generation));
  }
  else
  {
    logger::instance().warning(
      "config_subscriber: could not read the applied configuration generation at startup");
  }
}

void config_subscriber::reconcile_with_generation(
  std::string_view reason, const std::function<reconcile_result()>& action)
{
  std::lock_guard lock(m_reconcile_mutex);
  if (!cfg_client::is_node_process())
  {
    const reconcile_result result = action();
    if (!result.error.empty())
      logger::instance().warning(std::format(
        "config_subscriber: {} reconcile error: {}", reason, result.error));
    return;
  }

  if (auto blocked = write_gate_block(reason))
  {
    m_cfg.report_node_config_consumer(m_confirmed_generation, *blocked);
    return;
  }

  for (int attempt = 0; attempt < 3; ++attempt)
  {
    std::uint64_t before = 0;
    if (!m_cfg.get_node_config_generation(before))
    {
      const std::string error =
        "could not read the applied configuration generation from local VmsCfg";
      logger::instance().warning(std::format(
        "config_subscriber: {} reconcile error: {}", reason, error));
      m_cfg.report_node_config_consumer(m_confirmed_generation, error);
      return;
    }

    m_reconcile_generation = before;
    // A new applied generation changes the whole local slice, not only the cameras an addressed
    // event named; a partial update must therefore run the full reload before confirming.
    const bool full_reconcile = before != m_confirmed_generation || m_full_reconcile_required;
    reconcile_result result;
    if (full_reconcile)
    {
      fs_client::instance().invalidate_storage_cache();
      result = reload_cameras_core(reason);
    }
    else
    {
      result = action();
    }

    if (!result.read_ok)
    {
      // Keep the previously confirmed generation: a failed configuration read must not look
      // confirmed, and the execution error of one camera is not this failure.
      logger::instance().warning(std::format(
        "config_subscriber: {} reconcile read error: {}", reason, result.error));
      m_cfg.report_node_config_consumer(m_confirmed_generation, result.error);
      return;
    }

    std::string stop_error;
    if (!apply_assignment_stops(stop_error))
    {
      logger::instance().warning(std::format(
        "config_subscriber: {} reconcile read error: {}", reason, stop_error));
      m_cfg.report_node_config_consumer(m_confirmed_generation, stop_error);
      return;
    }
    if (!apply_device_purge_barriers(stop_error))
    {
      logger::instance().warning(std::format(
        "config_subscriber: {} reconcile read error: {}", reason, stop_error));
      m_cfg.report_node_config_consumer(m_confirmed_generation, stop_error);
      return;
    }
    // Close any drained previous-local-revision tail immediately; if facts remain queued or
    // outboxed, the tail loop waits and retries across FS outages and process restarts.
    drain_camera_assignment_tails(std::chrono::milliseconds(0));

    std::uint64_t after = 0;
    if (!m_cfg.get_node_config_generation(after))
    {
      const std::string error =
        "could not read the applied configuration generation after reconciliation";
      logger::instance().warning(std::format(
        "config_subscriber: {} reconcile error: {}", reason, error));
      m_cfg.report_node_config_consumer(m_confirmed_generation, error);
      return;
    }
    if (after != before)
    {
      logger::instance().info(std::format(
        "config_subscriber: generation moved {} -> {} during {}, repeating full reconcile",
        before, after, reason));
      // m_confirmed_generation stays on the old value, so the next attempt is a full reconcile.
      continue;
    }

    m_confirmed_generation = after;
    m_full_reconcile_required = false;
    if (after > 0)
      m_cfg.report_node_config_consumer(after, result.error);
    return;
  }

  m_cfg.report_node_config_consumer(
    m_confirmed_generation, "configuration generation changed during reconciliation");
}

bool config_subscriber::apply_assignment_stops(std::string& error)
{
  if (!cfg_client::is_node_process())
    return true;
  std::vector<vms::cfg::CameraAssignmentStopState> stops;
  if (!m_cfg.list_camera_assignment_stops(stops))
  {
    error = "failed to list camera assignment stops from local VmsCfg";
    return false;
  }
  std::unordered_set<std::string> active;
  for (const auto& stop : stops)
  {
    bool required = false;
    for (const auto& executor : stop.required_executors())
    {
      if (executor == m_cfg.server_id())
      {
        required = true;
        break;
      }
    }
    if (!required)
      continue;
    active.insert(stop.camera_id());
    edge_import_manager::instance().block_camera(stop.camera_id());
    edge_import_manager::instance().cancel_for_camera(stop.camera_id());
    int removed = 0;
    remove_camera_locked(stop.camera_id(), "assignment stopping", removed);
    // No new import can start and the live writers are closed; wait for the running import worker
    // to exit and close its output before draining the ingest tail. An empty queue while the
    // worker still holds an open segment is not a drained tail.
    if (!edge_import_manager::instance().wait_for_camera_workers(
          stop.camera_id(), k_stop_barrier_timeout))
    {
      logger::instance().warning(std::format(
        "config_subscriber: edge import worker for camera '{}' did not exit; stop not confirmed yet",
        stop.camera_id()));
      continue;
    }
    // The old revision's final clip facts must be admitted before this node confirms the stop;
    // otherwise the Site could release the fence while the outbox still holds a tail.
    if (!fs_client::instance().wait_for_camera_ingest(
          stop.camera_id(), k_stop_barrier_timeout))
    {
      logger::instance().warning(std::format(
        "config_subscriber: ingest tail for camera '{}' did not drain; stop not confirmed yet",
        stop.camera_id()));
      continue;
    }
    if (m_cfg.report_camera_assignment_stop(
          stop.move_id(), stop.camera_id(), stop.assignment_revision(), std::string()))
    {
      logger::instance().info(std::format(
        "config_subscriber: confirmed assignment stop for camera '{}' move {} revision {}",
        stop.camera_id(), stop.move_id(), stop.assignment_revision()));
    }
  }
  for (const auto& camera_id : m_blocked_assignment_cameras)
  {
    if (active.count(camera_id))
      continue;
    // The stop disappearing is not ownership: a camera moved to another node must not become
    // importable here just because this node no longer sees its stop slice. Lift the ban only
    // when the applied configuration still assigns the camera to this node.
    if (camera_owned_here(camera_id))
      edge_import_manager::instance().unblock_camera(camera_id);
    else
      active.insert(camera_id);
  }
  m_blocked_assignment_cameras = std::move(active);
  return true;
}

bool config_subscriber::camera_owned_here(const std::string& camera_id)
{
  camera_entry entry;
  std::string error;
  if (!m_cfg.get_camera(camera_id, entry, error))
    return false;
  return entry.found && entry.enabled && entry.container_id == m_cfg.server_id()
    && entry.assignment_revision > 0;
}

bool config_subscriber::apply_device_purge_barriers(std::string& error)
{
  if (!cfg_client::is_node_process())
    return true;
  std::vector<vms::cfg::DevicePurgeBarrierState> barriers;
  if (!m_cfg.list_device_purge_barriers(barriers))
  {
    error = "failed to list device purge barriers from local VmsCfg";
    return false;
  }
  for (const auto& barrier : barriers)
  {
    bool required = false;
    for (const auto& executor : barrier.required_executors())
    {
      if (executor == m_cfg.server_id())
      {
        required = true;
        break;
      }
    }
    if (!required)
      continue;
    bool confirmed = false;
    for (const auto& executor : barrier.executors())
    {
      if (executor.executor_id() == m_cfg.server_id() && executor.error().empty())
      {
        confirmed = true;
        break;
      }
    }
    if (confirmed)
      continue;
    const std::string& device_id = barrier.device_id();
    edge_import_manager::instance().block_camera(device_id);
    edge_import_manager::instance().cancel_for_camera(device_id);
    int removed = 0;
    remove_camera_locked(device_id, "device history purge", removed);
    if (!edge_import_manager::instance().wait_for_camera_workers(
          device_id, k_stop_barrier_timeout))
    {
      logger::instance().warning(std::format(
        "config_subscriber: edge import worker for purged device '{}' did not exit; stop not confirmed yet",
        device_id));
      continue;
    }
    // A delayed ingest tail of this camera must drain before the process confirms the stop;
    // otherwise the Site could purge while a late clip fact is still on its way.
    if (!fs_client::instance().wait_for_camera_ingest(
          device_id, k_stop_barrier_timeout))
    {
      logger::instance().warning(std::format(
        "config_subscriber: ingest tail for purged device '{}' did not drain; stop not confirmed yet",
        device_id));
      continue;
    }
    if (m_cfg.report_device_purge_stop(device_id, std::string()))
    {
      logger::instance().info(std::format(
        "config_subscriber: confirmed history purge stop for device '{}' kind {}",
        device_id, barrier.kind()));
    }
  }
  return true;
}

void config_subscriber::drain_camera_assignment_tails(std::chrono::milliseconds wait_timeout)
{
  if (!cfg_client::is_node_process())
    return;
  std::lock_guard drain_lock(m_tail_drain_mutex);
  std::vector<vms::cfg::CameraAssignmentTailState> tails;
  if (!m_cfg.list_camera_assignment_tails(tails))
  {
    m_tail_drain_pending.store(false);
    return;
  }
  // Wait per camera rather than per row: one camera-wide drain makes every recorded previous
  // revision final fact ingestible before their admissions close.
  std::map<std::string, std::vector<std::uint64_t>> revisions_by_camera;
  for (const auto& tail : tails)
  {
    if (!tail.camera_id().empty() && tail.assignment_revision() > 0)
      revisions_by_camera[tail.camera_id()].push_back(tail.assignment_revision());
  }
  bool pending = false;
  for (const auto& [camera_id, revisions] : revisions_by_camera)
  {
    if (!fs_client::instance().wait_for_camera_ingest(camera_id, wait_timeout))
    {
      logger::instance().debug(std::format(
        "config_subscriber: ingest tail for camera '{}' did not drain; keeping assignment tail admission open",
        camera_id));
      pending = true;
      continue;
    }
    for (const auto revision : revisions)
    {
      if (m_cfg.report_camera_assignment_tail_drained(camera_id, revision))
      {
        logger::instance().info(std::format(
          "config_subscriber: confirmed assignment tail drained for camera '{}' revision {}",
          camera_id, revision));
      }
      else
      {
        pending = true;
      }
    }
  }
  m_tail_drain_pending.store(pending);
  if (pending)
    m_tail_drain_wait.notify_one();
}

void config_subscriber::tail_drain_loop()
{
  while (true)
  {
    {
      std::unique_lock lock(m_tail_drain_wait_mutex);
      m_tail_drain_wait.wait(lock, [this] {
        return m_tail_drain_stop || m_tail_drain_pending.load();
      });
      if (m_tail_drain_stop)
        return;
      m_tail_drain_pending.store(false);
    }
    drain_camera_assignment_tails(std::chrono::seconds(2));
    std::unique_lock lock(m_tail_drain_wait_mutex);
    if (!m_tail_drain_stop && m_tail_drain_pending.load())
      m_tail_drain_wait.wait_for(lock, std::chrono::milliseconds(500), [this] {
        return m_tail_drain_stop;
      });
  }
}

void config_subscriber::reload_cameras(std::string_view reason)
{
  reconcile_with_generation(reason, [this, reason]() { return reload_cameras_core(reason); });
}

std::optional<std::string> config_subscriber::write_gate_block(std::string_view reason)
{
  const auto gate = m_cfg.check_node_write_gate();
  if (gate.state == node_write_gate_state::allowed)
    return std::nullopt;
  if (gate.state == node_write_gate_state::denied)
  {
    int removed = 0;
    for (const auto& camera_info : m_cameras.list_cameras())
      remove_camera_locked(camera_info.camera_id, "node write admission is not granted", removed);
    m_revisions.clear();
    // Nothing runs for the previously confirmed generation now; re-admission must reconcile the
    // whole local slice instead of trusting an old confirmation.
    m_full_reconcile_required = true;
    logger::instance().warning(std::format(
      "config_subscriber: {}: {}; stopped {} camera(s)", reason, gate.reason, removed));
    return gate.reason;
  }
  // The local VmsCfg RPC failed: this is not a refusal, so already running cameras continue,
  // but no new camera is started and the generation is not confirmed until the next reconcile.
  logger::instance().warning(std::format(
    "config_subscriber: {}: {}; keeping current cameras and retrying", reason, gate.reason));
  return gate.reason;
}

config_subscriber::reconcile_result config_subscriber::reload_cameras_core(std::string_view reason)
{
  camera_list loaded;
  if (!m_cfg.list_cameras(loaded))
  {
    logger::instance().warning(std::format(
      "config_subscriber: failed to list cameras from VmsCfg ({})", reason));
    return { false, "failed to list cameras from VmsCfg" };
  }
  const auto& cfg_list = loaded.entries;
  bool read_ok = true;
  std::string read_error;
  const auto mtx_publish_by_id = build_media_mtx_publish_map();
  if (!mtx_publish_by_id)
  {
    read_ok = false;
    read_error = "failed to list MediaMTX servers";
    logger::instance().warning(std::format(
      "config_subscriber: failed to list MediaMTX servers ({}) — keeping current camera config",
      reason));
  }
  if (!loaded.rpc_failed_ids.empty())
  {
    read_ok = false;
    if (!read_error.empty())
      read_error += "; ";
    read_error += std::format("GetDevice failed for {} camera(s)", loaded.rpc_failed_ids.size());
  }

  // Build set of camera IDs that should be running on this server. Cameras whose GetDevice RPC
  // failed stay expected, so a transient VmsCfg error cannot remove them from this node.
  std::unordered_set<std::string> expected_ids(loaded.rpc_failed_ids.begin(), loaded.rpc_failed_ids.end());
  std::unordered_map<std::string, std::uint64_t> revisions;
  std::unordered_map<std::string, std::uint64_t> runtime_versions;
  std::string error;
  int configured = 0;
  int failed = 0;

  for (const auto& entry : cfg_list)
  {
    if (!entry.enabled)
      continue;
    const auto& c = entry.setup;

    expected_ids.insert(c.camera_id());

    if (!mtx_publish_by_id)
      continue;

    if (configure_entry(entry, *mtx_publish_by_id, error))
    {
      ++configured;
      revisions[c.camera_id()] = entry.config_revision;
      runtime_versions[c.camera_id()] = entry.runtime_version;
    }
    else
    {
      ++failed;
      logger::instance().warning(std::format(
        "config_subscriber: failed to configure camera '{}': {}", c.camera_id(), error));
    }
  }

  // Remove cameras that are no longer assigned to this server
  int removed = 0;
  for (const auto& camera_info : m_cameras.list_cameras())
  {
    if (!expected_ids.count(camera_info.camera_id))
      remove_camera_locked(camera_info.camera_id, "not on this server", removed);
  }
  m_revisions = std::move(revisions);
  m_runtime_versions = std::move(runtime_versions);

  logger::instance().info(std::format(
    "config_subscriber: full reload ({}): {} camera(s) configured, {} removed, {} failed",
    reason, configured, removed, failed));

  if (!read_ok)
    return { false, read_error };
  if (failed > 0)
    return { true, std::format("{} camera(s) failed to configure", failed) };
  return {};
}

void config_subscriber::update_cameras(
  const std::vector<std::string>& camera_ids, std::string_view reason)
{
  reconcile_with_generation(
    reason, [this, &camera_ids, reason]() { return update_cameras_core(camera_ids, reason); });
}

config_subscriber::reconcile_result config_subscriber::update_cameras_core(
  const std::vector<std::string>& camera_ids, std::string_view reason)
{
  bool read_ok = true;
  std::string read_error;
  const auto mtx_publish_by_id = build_media_mtx_publish_map();
  if (!mtx_publish_by_id)
  {
    read_ok = false;
    read_error = "failed to list MediaMTX servers";
    logger::instance().warning(std::format(
      "config_subscriber: failed to list MediaMTX servers ({}) — keeping current camera config",
      reason));
  }
  int configured = 0;
  int removed = 0;
  int failed = 0;

  for (const auto& camera_id : camera_ids)
  {
    camera_entry entry;
    std::string error;
    if (!m_cfg.get_camera(camera_id, entry, error))
    {
      // Leave the current configuration in place: an RPC failure is not a removal. Forget the
      // revision so the periodic resync retries even when the event did not move it.
      read_ok = false;
      if (!read_error.empty())
        read_error += "; ";
      read_error += error;
      m_revisions.erase(camera_id);
      m_runtime_versions.erase(camera_id);
      logger::instance().warning(std::format(
        "config_subscriber: {}: {}", reason, error));
      continue;
    }

    if (!entry.found || !entry.enabled || entry.container_id != m_cfg.server_id())
    {
      const std::string_view why = !entry.found ? "not found"
        : !entry.enabled ? "disabled"
        : "moved to another server";
      remove_camera_locked(camera_id, why, removed);
      continue;
    }

    if (!mtx_publish_by_id)
    {
      m_revisions.erase(camera_id);
      m_runtime_versions.erase(camera_id);
      continue;
    }

    if (configure_entry(entry, *mtx_publish_by_id, error))
    {
      ++configured;
      m_revisions[camera_id] = entry.config_revision;
      m_runtime_versions[camera_id] = entry.runtime_version;
    }
    else
    {
      ++failed;
      m_revisions.erase(camera_id);
      m_runtime_versions.erase(camera_id);
      logger::instance().warning(std::format(
        "config_subscriber: failed to configure camera '{}': {}", camera_id, error));
    }
  }

  logger::instance().info(std::format(
    "config_subscriber: {} event: {} camera(s) configured, {} removed, {} failed",
    reason, configured, removed, failed));

  if (!read_ok)
    return { false, read_error };
  if (failed > 0)
    return { true, std::format("{} camera(s) failed to configure", failed) };
  return {};
}

void config_subscriber::resync_cameras(std::string_view reason)
{
  reconcile_with_generation(reason, [this, reason]() { return resync_cameras_core(reason); });
}

config_subscriber::reconcile_result config_subscriber::resync_cameras_core(std::string_view reason)
{
  // A new applied generation is a reason to re-read every camera even when the Site kept its
  // config_revision: not every declarative change is reflected in a camera revision.
  if (m_reconcile_generation != m_confirmed_generation)
  {
    m_revisions.clear();
    m_runtime_versions.clear();
  }

  std::vector<camera_summary> summaries;
  if (!m_cfg.list_camera_summaries(summaries))
  {
    logger::instance().warning(std::format(
      "config_subscriber: resync ({}) failed to list camera summaries", reason));
    return { false, "failed to list camera summaries" };
  }

  bool read_ok = true;
  std::string read_error;
  const auto mtx_publish_by_id = build_media_mtx_publish_map();
  if (!mtx_publish_by_id)
  {
    read_ok = false;
    read_error = "failed to list MediaMTX servers";
    logger::instance().warning(std::format(
      "config_subscriber: failed to list MediaMTX servers ({}) — keeping current camera config",
      reason));
  }
  const auto running = m_cameras.list_cameras();
  std::unordered_set<std::string> running_ids;
  for (const auto& camera_info : running)
    running_ids.insert(camera_info.camera_id);

  std::unordered_set<std::string> expected_ids;
  int configured = 0;
  int removed = 0;
  int failed = 0;

  for (const auto& summary : summaries)
  {
    const bool ours = summary.enabled && summary.container_id == m_cfg.server_id();
    if (!ours)
    {
      if (running_ids.count(summary.id))
        remove_camera_locked(summary.id, "disabled or on another server", removed);
      else
      {
        m_revisions.erase(summary.id);
        m_runtime_versions.erase(summary.id);
      }
      continue;
    }

    expected_ids.insert(summary.id);

    const auto revision = m_revisions.find(summary.id);
    const auto runtime_version = m_runtime_versions.find(summary.id);
    if (running_ids.count(summary.id)
        && revision != m_revisions.end()
        && revision->second == summary.config_revision
        && runtime_version != m_runtime_versions.end()
        && runtime_version->second == summary.runtime_version)
      continue;

    camera_entry entry;
    std::string error;
    if (!m_cfg.get_camera(summary.id, entry, error))
    {
      read_ok = false;
      if (!read_error.empty())
        read_error += "; ";
      read_error += error;
      logger::instance().warning(std::format(
        "config_subscriber: resync: {}", error));
      continue;
    }

    if (!entry.found || !entry.enabled || entry.container_id != m_cfg.server_id())
    {
      if (running_ids.count(summary.id))
        remove_camera_locked(summary.id, "no longer on this server", removed);
      else
      {
        m_revisions.erase(summary.id);
        m_runtime_versions.erase(summary.id);
      }
      continue;
    }

    if (!mtx_publish_by_id)
      continue;

    if (configure_entry(entry, *mtx_publish_by_id, error))
    {
      ++configured;
      m_revisions[summary.id] = entry.config_revision;
      m_runtime_versions[summary.id] = entry.runtime_version;
    }
    else
    {
      ++failed;
      m_revisions.erase(summary.id);
      m_runtime_versions.erase(summary.id);
      logger::instance().warning(std::format(
        "config_subscriber: failed to configure camera '{}': {}", summary.id, error));
    }
  }

  for (const auto& camera_info : running)
  {
    if (!expected_ids.count(camera_info.camera_id))
      remove_camera_locked(camera_info.camera_id, "no longer on this server", removed);
  }
  for (auto it = m_revisions.begin(); it != m_revisions.end();)
  {
    if (!expected_ids.count(it->first))
      it = m_revisions.erase(it);
    else
      ++it;
  }
  for (auto it = m_runtime_versions.begin(); it != m_runtime_versions.end();)
  {
    if (!expected_ids.count(it->first))
      it = m_runtime_versions.erase(it);
    else
      ++it;
  }

  if (configured > 0 || removed > 0 || failed > 0)
  {
    logger::instance().info(std::format(
      "config_subscriber: resync ({}): {} camera(s) configured, {} removed, {} failed",
      reason, configured, removed, failed));
  }
  else
  {
    logger::instance().debug(std::format(
      "config_subscriber: resync ({}): no changes across {} camera(s)", reason, summaries.size()));
  }

  if (!read_ok)
    return { false, read_error };
  if (failed > 0)
    return { true, std::format("{} camera(s) failed to reconcile", failed) };
  return {};
}

void config_subscriber::start_periodic_resync()
{
  if (!m_tail_drain_thread.joinable())
  {
    {
      std::lock_guard lock(m_tail_drain_wait_mutex);
      m_tail_drain_stop = false;
    }
    m_tail_drain_thread = std::thread([this]() { tail_drain_loop(); });
  }
  if (!k_periodic_resync_enabled || m_resync_thread.joinable())
    return;

  {
    std::lock_guard lock(m_resync_wait_mutex);
    m_resync_stop = false;
  }
  m_resync_thread = std::thread([this]() {
    auto next_periodic = std::chrono::steady_clock::now() + k_resync_interval;
    std::optional<std::string> last_runtime_version;
    bool has_runtime_baseline = false;
    while (true)
    {
      {
        std::unique_lock lock(m_resync_wait_mutex);
        if (m_resync_wait.wait_for(
              lock, k_runtime_version_poll_interval, [this]() { return m_resync_stop; }))
          return;
      }
      if (m_status_store != nullptr)
      {
        const auto version = m_status_store->get_state(k_runtime_version_key);
        if (version.has_value())
        {
          if (has_runtime_baseline && *version != *last_runtime_version)
            resync_cameras("runtime-version");
          last_runtime_version = *version;
          has_runtime_baseline = true;
        }
      }
      if (std::chrono::steady_clock::now() >= next_periodic)
      {
        resync_cameras("periodic");
        next_periodic = std::chrono::steady_clock::now() + k_resync_interval;
      }
    }
  });
}

void config_subscriber::stop_periodic_resync()
{
  {
    std::lock_guard lock(m_tail_drain_wait_mutex);
    m_tail_drain_stop = true;
  }
  m_tail_drain_wait.notify_all();
  if (m_tail_drain_thread.joinable())
    m_tail_drain_thread.join();
  {
    std::lock_guard lock(m_resync_wait_mutex);
    m_resync_stop = true;
  }
  m_resync_wait.notify_all();
  if (m_resync_thread.joinable())
    m_resync_thread.join();
}
