#pragma once

#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdint>
#include <functional>
#include <mutex>
#include <optional>
#include <string>
#include <string_view>
#include <thread>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include <grpcpp/grpcpp.h>

#include "camera_manager.h"
#include "grpc_layer/cfg_client.h"
#include "grpc_layer/state_store_client.h"
#include "dapr/proto/runtime/v1/appcallback.grpc.pb.h"

// Implements Dapr AppCallback to receive pub/sub events.
//
// device-config-changed is the declarative configuration of cameras: {kind, integration, device_ids,
// container_ids}. Only camera events addressed to this node (container_ids empty or containing
// APP_ID) are applied; an empty device_ids means "everything on this node" and triggers a full
// reload, otherwise only the named cameras are re-read.
// camera-runtime-changed is the effective runtime state (schedule boundaries, alarm overrides):
// {server_id, camera_ids}, applied to the named cameras or all cameras of this node.
// storage-config-changed only drops cached storage assignments.
class config_subscriber final : public dapr::proto::runtime::v1::AppCallback::Service
{
public:
  config_subscriber(
    camera_manager& cameras, cfg_client& cfg, std::string pubsub_name,
    state_store_client* status_store = nullptr);
  ~config_subscriber() override;

  grpc::Status ListTopicSubscriptions(
    grpc::ServerContext* context,
    const google::protobuf::Empty* request,
    dapr::proto::runtime::v1::ListTopicSubscriptionsResponse* response) override;

  grpc::Status OnTopicEvent(
    grpc::ServerContext* context,
    const dapr::proto::runtime::v1::TopicEventRequest* request,
    dapr::proto::runtime::v1::TopicEventResponse* response) override;

  // New launch first reads the applied generation from the local VmsCfg database before the
  // first reconcile. Only a Node process (TAVMS_ROLE=node) confirms a generation.
  void initialize_generation();

  // Fetches the current camera config from VmsCfg and reconciles video_srv's in-memory
  // camera set against it (respecting `disabled`). Used both on pub/sub events and at
  // startup, so there is a single place that knows how to build a camera from config.
  void reload_cameras(std::string_view reason = "startup");

  // Applies only the named cameras: configures enabled ones that belong to this node and removes
  // missing, disabled or moved ones. An RPC error leaves a camera as it is until the next event or
  // full resync.
  void update_cameras(const std::vector<std::string>& camera_ids, std::string_view reason);

  // Compares ListDevices summaries (config_revision) against what this service last applied and
  // calls GetDevice only for changed, new or missing cameras.
  void resync_cameras(std::string_view reason);

  void start_periodic_resync();
  void stop_periodic_resync();

private:
  using mtx_publish_map = std::unordered_map<std::string, webrtc_publish_config>;

  // A reconcile either completed the configuration read or not. A read failure is not confirmed;
  // a per-camera execution failure after a complete read still confirms the generation with the
  // error attached so configuration lag and execution errors stay distinct.
  struct reconcile_result
  {
    bool read_ok = true;
    std::string error;
  };

  // False when ListMediaMtxServers failed: callers must not apply a camera configuration with an
  // empty publish map, because that would drop the router's push target and transcode setting.
  std::optional<mtx_publish_map> build_media_mtx_publish_map();
  bool configure_entry(const camera_entry& entry, const mtx_publish_map& mtx_publish_by_id,
    std::string& error);
  void remove_camera_locked(const std::string& camera_id, std::string_view why, int& removed);
  // Common Node gate before reload, addressed update and resync: only explicit write admission
  // and a valid applied configuration copy allow writers to start. A refusal stops the cameras;
  // an unavailable local RPC keeps them but starts no new ones and confirms no generation.
  std::optional<std::string> write_gate_block(std::string_view reason);

  // Runs one reconcile under a stable applied generation: reads the generation before and after,
  // repeats when it moved, confirms on success and reports the last confirmed generation with the
  // error on failure. A new generation on a Node always runs the full local reload before ack,
  // including dropping the cached fs_client storage assignments; the supplied partial action is
  // kept for the generation already confirmed. Holds m_reconcile_mutex across the whole attempt.
  void reconcile_with_generation(
    std::string_view reason, const std::function<reconcile_result()>& action);
  reconcile_result reload_cameras_core(std::string_view reason);
  reconcile_result update_cameras_core(
    const std::vector<std::string>& camera_ids, std::string_view reason);
  reconcile_result resync_cameras_core(std::string_view reason);
  bool apply_assignment_stops(std::string& error);
  bool apply_device_purge_barriers(std::string& error);
  // True only when the applied configuration still assigns this camera to this node.
  bool camera_owned_here(const std::string& camera_id);
  void drain_camera_assignment_tails(std::chrono::milliseconds wait_timeout);
  void tail_drain_loop();
  std::unordered_set<std::string> m_blocked_assignment_cameras;

  camera_manager& m_cameras;
  cfg_client&     m_cfg;
  std::string     m_pubsub_name;
  state_store_client* m_status_store = nullptr;

  // Serialises full reloads, partial updates and the resync so a stale read cannot overwrite a
  // newer event's result.
  std::mutex m_reconcile_mutex;
  // Last config_revision applied per camera; compared by resync_cameras.
  std::unordered_map<std::string, std::uint64_t> m_revisions;
  // Last runtime decision version applied per camera; compared separately so a missed
  // camera-runtime-changed event is caught without re-reading unchanged cameras.
  std::unordered_map<std::string, std::uint64_t> m_runtime_versions;
  // Last generation this process reconciled and confirmed (guarded by m_reconcile_mutex).
  std::uint64_t m_confirmed_generation = 0;
  // Generation observed at the start of the reconcile currently holding m_reconcile_mutex.
  std::uint64_t m_reconcile_generation = 0;
  // Set when a refusal stopped every camera (or the configuration was replaced), so the next
  // admitted reconcile must run the full reload even if the applied generation did not change.
  bool m_full_reconcile_required = false;

  std::thread              m_resync_thread;
  std::mutex               m_resync_wait_mutex;
  std::condition_variable  m_resync_wait;
  bool                     m_resync_stop = false;

  // Previous local revisions whose final clip facts are still draining. The media server lists
  // them from the local VmsCfg and confirms each after no queued/in-flight/outbox fact remains.
  std::mutex               m_tail_drain_mutex;
  std::atomic<bool>        m_tail_drain_pending{false};
  std::thread              m_tail_drain_thread;
  std::mutex               m_tail_drain_wait_mutex;
  std::condition_variable  m_tail_drain_wait;
  bool                     m_tail_drain_stop = false;

  static constexpr const char* k_device_topic = "device-config-changed";
  static constexpr const char* k_runtime_topic = "camera-runtime-changed";
  static constexpr const char* k_storage_topic = "storage-config-changed";
  static constexpr const char* k_camera_storage_topic = "camera-storage-changed";

  static constexpr std::chrono::minutes k_resync_interval{5};
  // Separate runtime recovery key poll (plan 47e §1): a moved key triggers a resync that only
  // re-reads cameras whose runtime_version changed.
  static constexpr const char* k_runtime_version_key = "camera-runtime-version";
  static constexpr std::chrono::seconds k_runtime_version_poll_interval{5};
  static constexpr std::chrono::seconds k_stop_barrier_timeout{30};
  // On by default: a missed event leaves video_srv with the old camera set until the next full
  // resync, and the revision walk costs one ListDevices pass per node every five minutes.
  static constexpr bool k_periodic_resync_enabled = true;
};
