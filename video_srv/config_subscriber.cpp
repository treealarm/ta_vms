#include "../shared/cpp/dapr_auth.h"
#include "config_subscriber.h"

#include "grpc_layer/fs_client.h"
#include "interfaces/web_rtc_utils.h"
#include "vms_cfg.pb.h"

#include <algorithm>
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
  camera_manager& cameras, cfg_client& cfg, std::string pubsub_name)
  : m_cameras(cameras)
  , m_cfg(cfg)
  , m_pubsub_name(std::move(pubsub_name))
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
  if (auto denied = dapr_auth::check_app_token(context); !denied.ok()) return denied;
  for (const char* topic : {k_device_topic, k_runtime_topic, k_storage_topic})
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

  if (request->topic() == k_storage_topic)
  {
    // Nothing to filter on and nothing to reload: the storage answers are simply no longer
    // trustworthy, and the next segment will ask again.
    logger::instance().info(
      "config_subscriber: storage configuration changed, dropping cached storage assignments");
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
    result[s.id()] = webrtc_publish_config{
      .rtsp_push_url = webrtc_rtsp_detail::with_userinfo(base, s.publish_user(), s.publish_pass()),
      .transcode_hevc = s.transcode_hevc(),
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
      .policy               = proto_mapper::recording_policy_for_stream(s, c.schedule_active()),
      .web_rtc              = s.web_rtc(),
      .webrtc              = publish,
    });
  }

  return m_cameras.configure_camera(c.camera_id(), user, pass, streams, error);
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
}

void config_subscriber::reload_cameras(std::string_view reason)
{
  std::lock_guard lock(m_reconcile_mutex);

  camera_list loaded;
  if (!m_cfg.list_cameras(loaded))
  {
    logger::instance().warning(std::format(
      "config_subscriber: failed to list cameras from VmsCfg ({})", reason));
    return;
  }
  const auto& cfg_list = loaded.entries;
  const auto mtx_publish_by_id = build_media_mtx_publish_map();
  if (!mtx_publish_by_id)
  {
    logger::instance().warning(std::format(
      "config_subscriber: failed to list MediaMTX servers ({}) — keeping current camera config",
      reason));
  }

  // Build set of camera IDs that should be running on this server. Cameras whose GetDevice RPC
  // failed stay expected, so a transient VmsCfg error cannot remove them from this node.
  std::unordered_set<std::string> expected_ids(loaded.rpc_failed_ids.begin(), loaded.rpc_failed_ids.end());
  std::unordered_map<std::string, std::uint64_t> revisions;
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
    {
      ++failed;
      continue;
    }

    if (configure_entry(entry, *mtx_publish_by_id, error))
    {
      ++configured;
      revisions[c.camera_id()] = entry.config_revision;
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

  logger::instance().info(std::format(
    "config_subscriber: full reload ({}): {} camera(s) configured, {} removed, {} failed",
    reason, configured, removed, failed));
}

void config_subscriber::update_cameras(
  const std::vector<std::string>& camera_ids, std::string_view reason)
{
  std::lock_guard lock(m_reconcile_mutex);

  const auto mtx_publish_by_id = build_media_mtx_publish_map();
  if (!mtx_publish_by_id)
  {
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
      ++failed;
      m_revisions.erase(camera_id);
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
      ++failed;
      m_revisions.erase(camera_id);
      continue;
    }

    if (configure_entry(entry, *mtx_publish_by_id, error))
    {
      ++configured;
      m_revisions[camera_id] = entry.config_revision;
    }
    else
    {
      ++failed;
      m_revisions.erase(camera_id);
      logger::instance().warning(std::format(
        "config_subscriber: failed to configure camera '{}': {}", camera_id, error));
    }
  }

  logger::instance().info(std::format(
    "config_subscriber: {} event: {} camera(s) configured, {} removed, {} failed",
    reason, configured, removed, failed));
}

void config_subscriber::resync_cameras(std::string_view reason)
{
  std::lock_guard lock(m_reconcile_mutex);

  std::vector<camera_summary> summaries;
  if (!m_cfg.list_camera_summaries(summaries))
  {
    logger::instance().warning(std::format(
      "config_subscriber: resync ({}) failed to list camera summaries", reason));
    return;
  }

  const auto mtx_publish_by_id = build_media_mtx_publish_map();
  if (!mtx_publish_by_id)
  {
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
        m_revisions.erase(summary.id);
      continue;
    }

    expected_ids.insert(summary.id);

    const auto revision = m_revisions.find(summary.id);
    if (running_ids.count(summary.id)
        && revision != m_revisions.end()
        && revision->second == summary.config_revision)
      continue;

    camera_entry entry;
    std::string error;
    if (!m_cfg.get_camera(summary.id, entry, error))
    {
      ++failed;
      logger::instance().warning(std::format(
        "config_subscriber: resync: {}", error));
      continue;
    }

    if (!entry.found || !entry.enabled || entry.container_id != m_cfg.server_id())
    {
      if (running_ids.count(summary.id))
        remove_camera_locked(summary.id, "no longer on this server", removed);
      else
        m_revisions.erase(summary.id);
      continue;
    }

    if (!mtx_publish_by_id)
    {
      ++failed;
      continue;
    }

    if (configure_entry(entry, *mtx_publish_by_id, error))
    {
      ++configured;
      m_revisions[summary.id] = entry.config_revision;
    }
    else
    {
      ++failed;
      m_revisions.erase(summary.id);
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
}

void config_subscriber::start_periodic_resync()
{
  if (!k_periodic_resync_enabled || m_resync_thread.joinable())
    return;

  {
    std::lock_guard lock(m_resync_wait_mutex);
    m_resync_stop = false;
  }
  m_resync_thread = std::thread([this]() {
    while (true)
    {
      {
        std::unique_lock lock(m_resync_wait_mutex);
        if (m_resync_wait.wait_for(
              lock, k_resync_interval, [this]() { return m_resync_stop; }))
          return;
      }
      resync_cameras("periodic");
    }
  });
}

void config_subscriber::stop_periodic_resync()
{
  {
    std::lock_guard lock(m_resync_wait_mutex);
    m_resync_stop = true;
  }
  m_resync_wait.notify_all();
  if (m_resync_thread.joinable())
    m_resync_thread.join();
}
