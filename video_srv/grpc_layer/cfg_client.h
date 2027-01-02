#pragma once

#include <cstdint>
#include <memory>
#include <string>
#include <vector>

#include <grpcpp/grpcpp.h>

#include "vms_cfg.grpc.pb.h"

using grpc::Channel;
using grpc::ClientContext;
using grpc::Status;

// One camera as the registry exposes it: the typed setup plus the summary's enabled flag. The
// disabled flag used to live inside CameraSetup; it is the device's now, and the typed message no
// longer carries it.
struct camera_entry
{
  vms::cfg::CameraSetup setup;
  bool enabled = true;
  std::string container_id;
  std::uint64_t config_revision = 0;
  std::uint64_t assignment_revision = 0;
  std::uint64_t runtime_version = 0;
  // Set by get_camera: false when VmsCfg answered that the device does not exist. list_cameras
  // only ever returns found entries.
  bool found = false;
};

// The summary fields a full resync compares without fetching each camera's configuration.
struct camera_summary
{
  std::string id;
  bool enabled = true;
  std::string container_id;
  std::uint64_t config_revision = 0;
  std::uint64_t assignment_revision = 0;
  std::uint64_t runtime_version = 0;
};

// The result of a full camera listing. GetDevice failures on individual cameras leave their ids
// here instead of silently dropping them: a full reconciliation must keep those cameras running
// rather than treating an RPC error as a removal.
struct camera_list
{
  std::vector<camera_entry> entries;
  std::vector<std::string> rpc_failed_ids;
};

enum class node_write_gate_state
{
  allowed,
  denied,
  unavailable,
};

struct node_write_gate_result
{
  node_write_gate_state state = node_write_gate_state::unavailable;
  std::string reason;
};

class cfg_client
{
public:
  cfg_client();
  /// True in a Node process (TAVMS_ROLE=node, trimmed and case-insensitive).
  static bool is_node_process();
  const std::string& server_id() const { return m_server_id; }
  bool list_cameras(camera_list& result);
  /// Reads the camera summaries on this server (no configuration payloads), for the resync that
  /// compares config_revision before calling GetDevice.
  bool list_camera_summaries(std::vector<camera_summary>& result);
  /// Fetches one camera through GetDevice. Returns false on an RPC error (error set) and leaves
  /// the caller's current configuration alone; returns true with entry.found == false when VmsCfg
  /// says the device does not exist.
  bool get_camera(const std::string& camera_id, camera_entry& entry, std::string& error);
  bool list_media_mtx_servers(std::vector<vms::cfg::MediaMtxServer>& result);
  /// This node's partners, as VmsCfg declares them in MEDIA_SERVER_PAIRS: the FS and the ONVIF
  /// service next to this media server. False (and logged) until VmsCfg lists this server with both.
  bool get_own_node(std::string& fs_id, std::string& onvif_id);
  /// Applied configuration generation of this node from the local VmsCfg database (0 while the
  /// node is unprovisioned). Used to bracket one reconcile and confirm its generation.
  bool get_node_config_generation(std::uint64_t& generation);
  /// Local write gate from the Node's VmsCfg: only an explicit admitted write admission and a
  /// valid applied configuration copy allow writers to start. A refused state is denied; an
  /// unreachable local VmsCfg is unavailable and must not be read as approval.
  node_write_gate_result check_node_write_gate();
  /// Confirms the generation this process reconciled (or reports an execution error at the last
  /// confirmed generation). One reconciliation reads one generation; the report is monotonic.
  bool report_node_config_consumer(std::uint64_t generation, const std::string& error);
  /// Node-local admission for commands of a configuration generation. Independent consumers are
  /// not checked: only the named consumer groups must have confirmed at least
  /// required_generation, and the node must have applied that generation.
  bool admit_node_config_command(
    std::uint64_t required_generation,
    const std::vector<std::string>& consumer_ids,
    std::string& reason);
  /// Assignment stop barriers active on this Node, read from its local VmsCfg.
  bool list_camera_assignment_stops(
    std::vector<vms::cfg::CameraAssignmentStopState>& stops);
  /// Confirms this process stopped its part of a camera for a Site move operation.
  bool report_camera_assignment_stop(
    const std::string& move_id,
    const std::string& camera_id,
    std::uint64_t assignment_revision,
    const std::string& error);
  /// Recorded previous local assignment revisions whose final clip facts are still draining.
  bool list_camera_assignment_tails(
    std::vector<vms::cfg::CameraAssignmentTailState>& tails);
  /// Confirms the camera's ingest queue is empty for one recorded previous local revision.
  bool report_camera_assignment_tail_drained(
    const std::string& camera_id,
    std::uint64_t assignment_revision);
  /// Durable device history purge barriers active on this Node, read from its local VmsCfg.
  bool list_device_purge_barriers(
    std::vector<vms::cfg::DevicePurgeBarrierState>& barriers);
  /// Confirms this process stopped its part of a device whose history is being purged.
  bool report_device_purge_stop(
    const std::string& device_id,
    const std::string& error);
private:
  std::string m_app_id;
  std::string m_server_id;
  std::shared_ptr<grpc::Channel> m_channel;
  std::unique_ptr<vms::cfg::CfgService::Stub> m_stub;
};
