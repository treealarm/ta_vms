// Regression for the camera assignment move / device purge stop barrier (plan 47d review card
// 08): a running edge import worker with an open segment and an empty ingest queue must not let
// the node confirm the stop. The stop is confirmed only after the worker exits (closing its
// segment and enqueuing the final clip fact) and VmsFs has answered that fact. A camera that left
// this node does not become importable when its stop disappears, and a late old-revision command
// creates no file.
//
// The real edge_import_manager, edge_import_worker, onvif replay client, config_subscriber,
// cfg_client, camera_control_service and fs_client run against fake local CfgService/FsService
// gRPC servers and a minimal ONVIF replay RTSP source.

#include <algorithm>
#include <atomic>
#include <chrono>
#include <condition_variable>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <format>
#include <fstream>
#include <functional>
#include <iostream>
#include <mutex>
#include <optional>
#include <sstream>
#include <string>
#include <thread>
#include <vector>

#include <grpcpp/grpcpp.h>

extern "C" {
#include <libavutil/base64.h>
#include <sys/socket.h>
#include <netinet/in.h>
#include <arpa/inet.h>
#include <unistd.h>
}

#include "grpc_layer/camera_control_service.h"
#include "camera_manager.h"
#include "config_subscriber.h"
#include "edge_import/edge_import_manager.h"
#include "grpc_layer/fs_client.h"
#include "logger/logger.h"
#include "vms_cfg.grpc.pb.h"
#include "vms_control.pb.h"
#include "vms_fs.grpc.pb.h"

namespace {

const char* const k_node_id = "test-node";
const char* const k_other_node_id = "other-node";
const char* const k_camera_id = "22222222-2222-2222-2222-222222222222";
const char* const k_move_id = "44444444-4444-4444-4444-444444444444";
const char* const k_stream_name = "main";
const std::uint64_t k_old_revision = 1;
const std::uint64_t k_stop_revision = 2;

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

std::string read_file(const std::string& path)
{
  std::ifstream in(path, std::ios::binary);
  return std::string((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
}

std::string base64(const std::vector<std::uint8_t>& bytes)
{
  if (bytes.empty())
    return {};
  std::vector<char> out(4 * ((bytes.size() + 2) / 3) + 8);
  char* encoded = av_base64_encode(
    out.data(), static_cast<int>(out.size()),
    reinterpret_cast<const std::uint8_t*>(bytes.data()), static_cast<int>(bytes.size()));
  if (!encoded)
    return {};
  return std::string(encoded);
}

struct h264_access_unit
{
  std::vector<std::uint8_t> sps;
  std::vector<std::uint8_t> pps;
  std::vector<std::uint8_t> idr;
  bool valid() const { return !sps.empty() && !pps.empty() && !idr.empty(); }
};

// Splits an Annex B stream into its first SPS/PPS/IDR NAL units.
h264_access_unit parse_h264_access_unit(const std::string& bytes)
{
  h264_access_unit result;
  std::vector<std::size_t> starts;
  for (std::size_t i = 0; i + 3 < bytes.size(); ++i)
  {
    const auto* p = reinterpret_cast<const unsigned char*>(bytes.data() + i);
    if (p[0] == 0 && p[1] == 0 && p[2] == 1)
    {
      const std::size_t start = i + 3;
      starts.push_back(start);
      i += 2;
    }
    else if (i + 4 < bytes.size() && p[0] == 0 && p[1] == 0 && p[2] == 0 && p[3] == 1)
    {
      const std::size_t start = i + 4;
      starts.push_back(start);
      i += 3;
    }
  }
  for (std::size_t idx = 0; idx < starts.size(); ++idx)
  {
    const std::size_t begin = starts[idx];
    const std::size_t end = idx + 1 < starts.size() ? starts[idx + 1] - 3 : bytes.size();
    if (begin >= end)
      continue;
    // Trim the trailing zero of a 4-byte start code of the next NAL.
    std::size_t size = end - begin;
    while (idx + 1 < starts.size() && size > 0 && bytes[begin + size - 1] == '\0')
      --size;
    if (size == 0)
      continue;
    const std::uint8_t nal_type =
      static_cast<std::uint8_t>(bytes[begin]) & 0x1F;
    std::vector<std::uint8_t> nal(bytes.begin() + static_cast<std::ptrdiff_t>(begin),
                                  bytes.begin() + static_cast<std::ptrdiff_t>(begin + size));
    if (nal_type == 7 && result.sps.empty())
      result.sps = std::move(nal);
    else if (nal_type == 8 && result.pps.empty())
      result.pps = std::move(nal);
    else if (nal_type == 5 && result.idr.empty())
      result.idr = std::move(nal);
  }
  return result;
}

class FakeCfgService final : public vms::cfg::CfgService::Service
{
public:
  mutable std::mutex mutex;
  std::string admission_state = "admitted";
  std::string apply_status = "applied";
  std::uint64_t generation = 1;
  std::vector<vms::cfg::CameraAssignmentStopState> stops;
  vms::cfg::CameraAssignmentStopState stop_state;
  std::vector<std::string> events;
  std::vector<vms::cfg::ReportCameraAssignmentStopRequest> stop_reports;
  bool camera_found = false;
  bool camera_enabled = true;
  std::string camera_container = k_node_id;
  std::uint64_t camera_revision = k_old_revision;

  grpc::Status GetNodeWriteAdmission(
    grpc::ServerContext*, const google::protobuf::Empty*,
    vms::cfg::NodeWriteAdmissionState* response) override
  {
    std::lock_guard lock(mutex);
    response->set_state(admission_state);
    return grpc::Status::OK;
  }

  grpc::Status GetNodeConfigApplyState(
    grpc::ServerContext*, const google::protobuf::Empty*,
    vms::cfg::NodeConfigApplyState* response) override
  {
    std::lock_guard lock(mutex);
    response->set_status(apply_status);
    response->set_server_id(k_node_id);
    response->set_generation(generation);
    return grpc::Status::OK;
  }

  grpc::Status GetNodeConfigGeneration(
    grpc::ServerContext*, const vms::cfg::NodeConfigGenerationRequest* request,
    vms::cfg::NodeConfigGeneration* response) override
  {
    std::lock_guard lock(mutex);
    response->set_server_id(request->server_id());
    response->set_generation(generation);
    return grpc::Status::OK;
  }

  grpc::Status ReportNodeConfigConsumer(
    grpc::ServerContext*, const vms::cfg::ReportNodeConfigConsumerRequest* request,
    vms::cfg::OperationStatus* response) override
  {
    std::lock_guard lock(mutex);
    events.push_back(std::format("consumer:{}:{}",
      request->generation(), request->error().empty() ? "ok" : "error"));
    response->set_success(true);
    return grpc::Status::OK;
  }

  grpc::Status GetNodeConfigCommandAdmission(
    grpc::ServerContext*, const vms::cfg::NodeConfigCommandAdmissionRequest* request,
    vms::cfg::NodeConfigCommandAdmission* response) override
  {
    std::lock_guard lock(mutex);
    response->set_applied_generation(generation);
    if (generation < request->required_generation())
    {
      response->set_allowed(false);
      response->set_reason("generation not applied");
      return grpc::Status::OK;
    }
    response->set_allowed(true);
    response->set_confirmed_generation(request->required_generation());
    return grpc::Status::OK;
  }

  grpc::Status ListMediaMtxServers(
    grpc::ServerContext*, const vms::cfg::ListMediaMtxServersRequest*,
    vms::cfg::ListMediaMtxServersResponse*) override
  {
    return grpc::Status::OK;
  }

  grpc::Status ListDevices(
    grpc::ServerContext*, const vms::cfg::ListDevicesRequest*,
    vms::cfg::ListDevicesResponse*) override
  {
    return grpc::Status::OK;
  }

  grpc::Status GetDevice(
    grpc::ServerContext*, const vms::cfg::GetDeviceRequest* request,
    vms::cfg::GetDeviceResponse* response) override
  {
    std::lock_guard lock(mutex);
    if (!camera_found)
    {
      response->set_found(false);
      return grpc::Status::OK;
    }
    response->set_found(true);
    auto* device = response->mutable_device();
    device->mutable_summary()->set_enabled(camera_enabled);
    device->mutable_summary()->set_container_id(camera_container);
    device->mutable_summary()->set_config_revision(1);
    device->mutable_camera()->set_camera_id(request->id());
    device->mutable_camera()->set_server_id(camera_container);
    device->mutable_camera()->set_assignment_revision(camera_revision);
    return grpc::Status::OK;
  }

  grpc::Status ListCameraAssignmentStops(
    grpc::ServerContext*, const google::protobuf::Empty*,
    vms::cfg::CameraAssignmentStopList* response) override
  {
    std::lock_guard lock(mutex);
    for (const auto& stop : stops)
      *response->add_stops() = stop;
    return grpc::Status::OK;
  }

  grpc::Status ReportCameraAssignmentStop(
    grpc::ServerContext*, const vms::cfg::ReportCameraAssignmentStopRequest* request,
    vms::cfg::OperationStatus* response) override
  {
    std::lock_guard lock(mutex);
    events.push_back("stop_reported");
    stop_reports.push_back(*request);
    response->set_success(true);
    return grpc::Status::OK;
  }

  grpc::Status ListCameraAssignmentTails(
    grpc::ServerContext*, const google::protobuf::Empty*,
    vms::cfg::CameraAssignmentTailList*) override
  {
    return grpc::Status::OK;
  }

  grpc::Status ReportCameraAssignmentTailDrained(
    grpc::ServerContext*, const vms::cfg::ReportCameraAssignmentTailDrainedRequest*,
    vms::cfg::OperationStatus* response) override
  {
    response->set_success(true);
    return grpc::Status::OK;
  }

  grpc::Status ListDevicePurgeBarriers(
    grpc::ServerContext*, const google::protobuf::Empty*,
    vms::cfg::DevicePurgeBarrierList*) override
  {
    return grpc::Status::OK;
  }

  std::size_t stop_report_count()
  {
    std::lock_guard lock(mutex);
    return stop_reports.size();
  }
};

class FakeFsService final : public vms::fs::FsService::Service
{
public:
  FakeFsService(std::string storage_root)
    : m_storage_root(std::move(storage_root))
  {
  }

  grpc::Status GetCameraStorage(
    grpc::ServerContext*, const vms::fs::GetCameraStorageRequest*,
    vms::fs::GetCameraStorageResponse* response) override
  {
    auto* storage = response->add_storages();
    storage->set_storage_id("storage-1");
    storage->set_root_path(m_storage_root);
    return grpc::Status::OK;
  }

  grpc::Status IngestClip(
    grpc::ServerContext*, const vms::fs::IngestClipRequest* request,
    vms::fs::OperationStatus* response) override
  {
    {
      std::lock_guard lock(m_mutex);
      m_requests.push_back(*request);
      m_events.push_back("ingest_received");
    }
    m_cv.notify_all();
    {
      std::unique_lock lock(m_mutex);
      m_cv.wait(lock, [this] { return m_release_reply; });
      m_events.push_back("ingest_replied");
    }
    m_cv.notify_all();
    response->set_status(vms::fs::OperationStatus::SUCCESS);
    response->set_clip_uid("33333333-3333-3333-3333-333333333333");
    return grpc::Status::OK;
  }

  void release_reply()
  {
    {
      std::lock_guard lock(m_mutex);
      m_release_reply = true;
    }
    m_cv.notify_all();
  }

  bool wait_for_ingest_received(std::chrono::milliseconds timeout)
  {
    std::unique_lock lock(m_mutex);
    return m_cv.wait_for(lock, timeout, [this] { return !m_requests.empty(); });
  }

  std::vector<vms::fs::IngestClipRequest> requests()
  {
    std::lock_guard lock(m_mutex);
    return m_requests;
  }

  std::vector<std::string> events()
  {
    std::lock_guard lock(m_mutex);
    return m_events;
  }

private:
  std::string m_storage_root;
  mutable std::mutex m_mutex;
  std::condition_variable m_cv;
  bool m_release_reply = false;
  std::vector<vms::fs::IngestClipRequest> m_requests;
  std::vector<std::string> m_events;
};

std::uint16_t read_port(int fd)
{
  sockaddr_in addr{};
  socklen_t len = sizeof(addr);
  if (getsockname(fd, reinterpret_cast<sockaddr*>(&addr), &len) != 0)
    return 0;
  return ntohs(addr.sin_port);
}

bool send_all_fd(int fd, const void* data, std::size_t size)
{
  const auto* bytes = static_cast<const char*>(data);
  std::size_t sent = 0;
  while (sent < size)
  {
    const ssize_t n = ::send(fd, bytes + sent, size - sent, MSG_NOSIGNAL);
    if (n <= 0)
      return false;
    sent += static_cast<std::size_t>(n);
  }
  return true;
}

std::string header_line(const std::string& request, const std::string& name)
{
  std::istringstream iss(request);
  std::string line;
  std::getline(iss, line);
  while (std::getline(iss, line))
  {
    if (line.size() <= name.size())
      continue;
    if (line.compare(0, name.size(), name) == 0
        && (line[name.size()] == ':' || line[name.size()] == ' '))
    {
      std::string value = line.substr(name.size() + 1);
      while (!value.empty() && (value.front() == ' ' || value.front() == '\t'))
        value.erase(value.begin());
      while (!value.empty() && (value.back() == '\r' || value.back() == ' '))
        value.pop_back();
      return value;
    }
  }
  return {};
}

// Minimal ONVIF replay RTSP source: DESCRIBE a single H.264 track with sprop parameter sets,
// accept SETUP/PLAY, send one keyframe, then hold the connection open until close_connection().
class MiniReplayServer
{
public:
  MiniReplayServer(h264_access_unit unit)
    : m_unit(std::move(unit))
  {
  }

  ~MiniReplayServer()
  {
    close_connection();
    stop();
  }

  bool start()
  {
    m_listen_fd = ::socket(AF_INET, SOCK_STREAM, 0);
    if (m_listen_fd < 0)
      return false;
    int yes = 1;
    setsockopt(m_listen_fd, SOL_SOCKET, SO_REUSEADDR, &yes, sizeof(yes));
    sockaddr_in addr{};
    addr.sin_family = AF_INET;
    addr.sin_addr.s_addr = htonl(INADDR_LOOPBACK);
    addr.sin_port = 0;
    if (::bind(m_listen_fd, reinterpret_cast<sockaddr*>(&addr), sizeof(addr)) != 0)
      return false;
    if (::listen(m_listen_fd, 1) != 0)
      return false;
    m_port = read_port(m_listen_fd);
    m_thread = std::thread([this] { serve(); });
    return m_port != 0;
  }

  int port() const { return m_port; }

  void close_connection()
  {
    {
      std::lock_guard lock(m_mutex);
      m_close_requested = true;
    }
    m_cv.notify_all();
  }

  bool wait_for_frame_sent(std::chrono::milliseconds timeout)
  {
    std::unique_lock lock(m_mutex);
    return m_cv.wait_for(lock, timeout, [this] { return m_frame_sent; });
  }

  void stop()
  {
    if (m_thread.joinable())
      m_thread.join();
    if (m_listen_fd >= 0)
    {
      ::close(m_listen_fd);
      m_listen_fd = -1;
    }
  }

private:
  void send_reply(int fd, int cseq, const std::string& headers, const std::string& body)
  {
    std::ostringstream reply;
    reply << "RTSP/1.0 200 OK\r\n"
          << "CSeq: " << cseq << "\r\n";
    if (!headers.empty())
      reply << headers;
    if (!body.empty())
      reply << "Content-Type: application/sdp\r\n"
            << "Content-Length: " << body.size() << "\r\n";
    reply << "\r\n" << body;
    const std::string text = reply.str();
    send_all_fd(fd, text.data(), text.size());
  }

  void send_rtp(int fd, int channel, bool marker, std::uint16_t seq,
    const std::vector<std::uint8_t>& nal)
  {
    std::vector<std::uint8_t> rtp;
    rtp.reserve(12 + nal.size());
    rtp.push_back(0x80);
    rtp.push_back(static_cast<std::uint8_t>((marker ? 0x80 : 0) | 96));
    rtp.push_back(static_cast<std::uint8_t>(seq >> 8));
    rtp.push_back(static_cast<std::uint8_t>(seq & 0xFF));
    for (int i = 0; i < 4; ++i)
      rtp.push_back(0);  // timestamp
    for (int i = 0; i < 4; ++i)
      rtp.push_back(0);  // ssrc
    rtp.insert(rtp.end(), nal.begin(), nal.end());
    if (rtp.size() > 65535)
      return;
    std::vector<std::uint8_t> frame(4);
    frame[0] = '$';
    frame[1] = static_cast<std::uint8_t>(channel);
    frame[2] = static_cast<std::uint8_t>((rtp.size() >> 8) & 0xFF);
    frame[3] = static_cast<std::uint8_t>(rtp.size() & 0xFF);
    frame.insert(frame.end(), rtp.begin(), rtp.end());
    send_all_fd(fd, frame.data(), frame.size());
  }

  void serve()
  {
    const int client = ::accept(m_listen_fd, nullptr, nullptr);
    if (client < 0)
      return;
    m_client_fd = client;
    std::string pending;
    char buf[4096];
    while (true)
    {
      const ssize_t n = ::recv(client, buf, sizeof(buf), 0);
      if (n <= 0)
        break;
      pending.append(buf, static_cast<std::size_t>(n));
      const auto end = pending.find("\r\n\r\n");
      if (end == std::string::npos)
        continue;
      const std::string request = pending.substr(0, end + 4);
      pending.erase(0, end + 4);
      std::istringstream first(request);
      std::string method;
      first >> method;
      const int cseq = std::atoi(header_line(request, "CSeq").c_str());
      if (method == "DESCRIBE")
      {
        const std::string sdp = std::format(
          "v=0\r\n"
          "o=- 0 0 IN IP4 127.0.0.1\r\n"
          "s=replay\r\n"
          "t=0 0\r\n"
          "m=video 0 RTP/AVP 96\r\n"
          "a=rtpmap:96 H264/90000\r\n"
          "a=control:trackID=0\r\n"
          "a=fmtp:96 packetization-mode=1; sprop-parameter-sets={},{}\r\n",
          base64(m_unit.sps), base64(m_unit.pps));
        send_reply(client, cseq, {}, sdp);
      }
      else if (method == "SETUP")
      {
        send_reply(client, cseq,
          "Transport: RTP/AVP/TCP;unicast;interleaved=0-1\r\n"
          "Session: 12345678\r\n", {});
      }
      else if (method == "PLAY")
      {
        send_reply(client, cseq, "Session: 12345678\r\n", {});
        std::this_thread::sleep_for(std::chrono::milliseconds(100));
        send_rtp(client, 0, false, 1, m_unit.sps);
        send_rtp(client, 0, false, 2, m_unit.pps);
        send_rtp(client, 0, true, 3, m_unit.idr);
        {
          std::lock_guard lock(m_mutex);
          m_frame_sent = true;
        }
        m_cv.notify_all();
        std::unique_lock lock(m_mutex);
        m_cv.wait(lock, [this] { return m_close_requested; });
        ::shutdown(client, SHUT_RDWR);
        break;
      }
      else
      {
        send_reply(client, cseq, {}, {});
      }
    }
    ::close(client);
    m_client_fd = -1;
  }

  h264_access_unit m_unit;
  int m_listen_fd = -1;
  int m_client_fd = -1;
  int m_port = 0;
  std::thread m_thread;
  std::mutex m_mutex;
  std::condition_variable m_cv;
  bool m_frame_sent = false;
  bool m_close_requested = false;
};

std::vector<std::filesystem::path> storage_files(const std::string& root)
{
  std::vector<std::filesystem::path> files;
  std::error_code ec;
  for (const auto& entry : std::filesystem::recursive_directory_iterator(root, ec))
  {
    if (!entry.is_regular_file())
      continue;
    const auto name = entry.path().filename().string();
    if (!name.empty() && name.front() == '.')
      continue;
    files.push_back(entry.path());
  }
  return files;
}

bool wait_until(const std::function<bool()>& predicate, std::chrono::milliseconds timeout)
{
  const auto deadline = std::chrono::steady_clock::now() + timeout;
  while (std::chrono::steady_clock::now() < deadline)
  {
    if (predicate())
      return true;
    std::this_thread::sleep_for(std::chrono::milliseconds(20));
  }
  return predicate();
}

edge_import_settings make_import_settings(const std::string& replay_uri)
{
  const auto now = std::chrono::system_clock::now();
  edge_import_settings settings;
  settings.camera_id = k_camera_id;
  settings.stream_name = k_stream_name;
  settings.replay_uri = replay_uri;
  settings.start_ts = now;
  settings.end_ts = now + std::chrono::seconds(60);
  settings.recording_start_ts = now;
  settings.segment_duration = std::chrono::seconds(60);
  settings.assignment_revision = k_old_revision;
  return settings;
}

}  // namespace

int main(int argc, char** argv)
{
  if (argc != 2)
  {
    std::cerr << "usage: edge_import_stop_barrier_test <h264-annex-b-file>\n";
    return 2;
  }
  if (std::getenv("VMS_LOG_PATH"))
    logger::instance().init("edge_import_stop_barrier_test");

  const h264_access_unit unit = parse_h264_access_unit(read_file(argv[1]));
  if (!unit.valid())
  {
    std::cerr << "could not read SPS/PPS/IDR from " << argv[1] << "\n";
    return 2;
  }

  FakeCfgService cfg_service;
  vms::cfg::CameraAssignmentStopState stop;
  stop.set_move_id(k_move_id);
  stop.set_camera_id(k_camera_id);
  stop.set_assignment_revision(k_stop_revision);
  stop.set_server_id(k_node_id);
  stop.add_required_executors(k_node_id);
  cfg_service.stop_state = stop;
  cfg_service.stops.push_back(stop);
  {
    std::lock_guard lock(cfg_service.mutex);
    cfg_service.camera_found = false;
    cfg_service.camera_container = k_node_id;
    cfg_service.camera_revision = k_old_revision;
  }

  const auto work_root =
    std::filesystem::temp_directory_path() /
    std::format("ta-vms-edge-stop-barrier-{}", std::chrono::steady_clock::now().time_since_epoch().count());
  const std::string storage_root = (work_root / "storage").string();
  std::filesystem::create_directories(storage_root);

  FakeFsService fs_service(storage_root);
  int port = 0;
  grpc::ServerBuilder builder;
  builder.AddListeningPort("127.0.0.1:0", grpc::InsecureServerCredentials(), &port);
  builder.RegisterService(&cfg_service);
  builder.RegisterService(&fs_service);
  auto server = builder.BuildAndStart();
  if (!server || port == 0)
  {
    std::cerr << "failed to start fake CfgService/FsService\n";
    return 2;
  }

  setenv("DAPR_GRPC_PORT", std::to_string(port).c_str(), 1);
  setenv("DAPR_CFG_APP_ID", "vmscfg", 1);
  setenv("APP_ID", k_node_id, 1);
  setenv("TAVMS_ROLE", "node", 1);
  setenv("VMS_STORAGE_BASE_PATH", storage_root.c_str(), 1);
  fs_client::set_fs_app_id("vmsfs");

  MiniReplayServer replay(unit);
  if (!replay.start())
  {
    std::cerr << "failed to start mini replay RTSP server\n";
    return 2;
  }
  const std::string replay_uri = std::format("rtsp://127.0.0.1:{}/replay", replay.port());

  // 1. Start a real edge import. The worker opens a segment and writes one keyframe, then blocks
  //    reading the next packet. No final ingest fact exists yet: the ingest queue is empty.
  std::string start_error;
  const auto started = edge_import_manager::instance().start(
    make_import_settings(replay_uri), start_error);
  check(started.has_value(), std::format("edge import started ({})", start_error));
  if (!started)
  {
    server->Shutdown();
    return 1;
  }
  check(wait_until([&] { return replay.wait_for_frame_sent(std::chrono::milliseconds(0)); },
                   std::chrono::seconds(10))
          && wait_until([&] {
               const auto files = storage_files(storage_root);
               return !files.empty() && std::filesystem::file_size(files.front()) > 0;
             }, std::chrono::seconds(10)),
    "worker holds an open segment with a written keyframe");
  const auto files_before_stop = storage_files(storage_root);
  check(fs_service.requests().empty(),
    "an open segment has not sent its final ingest fact yet (empty queue)");
  check(cfg_service.stop_report_count() == 0, "no stop confirmation before the barrier runs");
  // Let the worker finish its progress callback and block reading the next packet.
  std::this_thread::sleep_for(std::chrono::milliseconds(200));

  // 2. Run the stop barrier reconcile in the background; it must wait for the worker, not confirm.
  camera_manager manager;
  cfg_client cfg;
  camera_control_service control(manager, cfg);
  config_subscriber subscriber(manager, cfg, "orderpubsub");

  std::thread reconcile_thread([&] { subscriber.reload_cameras("stop-barrier"); });
  std::this_thread::sleep_for(std::chrono::milliseconds(300));
  check(cfg_service.stop_report_count() == 0,
    "stop is not confirmed while the import worker still runs with an empty queue");
  check(fs_service.requests().empty(),
    "no final ingest fact is sent before the worker closes its segment");

  // 3. Let the worker leave its blocked read: it closes the segment and enqueues the final fact.
  //    The fake VmsFs holds the reply, so the ingest tail is not drained yet.
  replay.close_connection();
  check(fs_service.wait_for_ingest_received(std::chrono::seconds(10)),
    "worker exit enqueued the final clip fact to VmsFs");
  const auto requests_after_close = fs_service.requests();
  check(requests_after_close.size() == 1, "exactly one final clip fact was enqueued");
  if (!requests_after_close.empty())
  {
    const auto& clip = requests_after_close.front().clip();
    check(clip.camera_id() == k_camera_id && clip.has_end_ts()
          && clip.assignment_revision() == k_old_revision,
      "final fact carries the closed segment and the old assignment revision");
  }
  std::this_thread::sleep_for(std::chrono::milliseconds(200));
  check(cfg_service.stop_report_count() == 0,
    "stop is not confirmed before VmsFs answers the final ingest fact");

  // 4. Release the VmsFs reply: the tail drains and the stop is confirmed exactly once, after it.
  fs_service.release_reply();
  reconcile_thread.join();
  check(cfg_service.stop_report_count() == 1,
    "stop is confirmed exactly once after the worker exit and ingest drain");
  {
    std::lock_guard lock(cfg_service.mutex);
    if (!cfg_service.stop_reports.empty())
    {
      const auto& report = cfg_service.stop_reports.front();
      check(report.move_id() == k_move_id && report.camera_id() == k_camera_id
            && report.assignment_revision() == k_stop_revision
            && report.executor_id() == k_node_id && report.error().empty(),
        "stop confirmation names the move, camera, revision and executor");
    }
    const auto& cfg_events = cfg_service.events;
    const auto& fs_events = fs_service.events();
    const auto reply_it = std::find(fs_events.begin(), fs_events.end(), "ingest_replied");
    check(reply_it != fs_events.end(), "VmsFs answered the final fact");
    const auto stop_it = std::find(cfg_events.begin(), cfg_events.end(), "stop_reported");
    check(std::count(cfg_events.begin(), cfg_events.end(), "stop_reported") == 1,
      "the stop barrier produced exactly one transition after the exit and drain");
    check(stop_it != cfg_events.end()
          && stop_it + 1 != cfg_events.end()
          && *(stop_it + 1) == "consumer:1:ok",
      "the stop confirmation completes before the reconcile acknowledges the generation");
  }

  // 5. The stop disappeared from the local slice, but the camera belongs to another node now.
  //    The import ban must survive: it is lifted only for a camera still owned by this node.
  {
    std::lock_guard lock(cfg_service.mutex);
    cfg_service.stops.clear();
    cfg_service.camera_found = true;
    cfg_service.camera_enabled = true;
    cfg_service.camera_container = k_other_node_id;
    cfg_service.camera_revision = k_stop_revision;
  }
  subscriber.reload_cameras("stop-gone");
  {
    std::string error;
    const auto restarted = edge_import_manager::instance().start(
      make_import_settings(replay_uri), error);
    check(!restarted.has_value(),
      "a departed camera stays blocked when its stop disappears (no new import)");
  }

  // 6. A late command of the old revision must be refused by current ownership and create no file.
  grpc::ServerContext command_context;
  vms::control::EdgeImportRequest request;
  request.set_camera_id(k_camera_id);
  request.set_stream_name(k_stream_name);
  request.set_replay_uri(replay_uri);
  request.set_start_unix_ms(std::chrono::duration_cast<std::chrono::milliseconds>(
    std::chrono::system_clock::now().time_since_epoch()).count());
  request.set_end_unix_ms(request.start_unix_ms() + 60000);
  request.set_recording_start_unix_ms(request.start_unix_ms());
  request.set_assignment_revision(k_old_revision);
  request.set_required_generation(1);
  vms::control::EdgeImportJob job;
  const auto late_departed = control.StartEdgeImport(&command_context, &request, &job);
  check(late_departed.error_code() == grpc::StatusCode::FAILED_PRECONDITION,
    "a command for a camera owned by another node is refused");

  {
    std::lock_guard lock(cfg_service.mutex);
    cfg_service.camera_container = k_node_id;
    cfg_service.camera_revision = k_stop_revision;
  }
  const auto late_stale = control.StartEdgeImport(&command_context, &request, &job);
  check(late_stale.error_code() == grpc::StatusCode::FAILED_PRECONDITION,
    "a late old-revision command is refused after the move fence");
  std::this_thread::sleep_for(std::chrono::milliseconds(200));
  const auto files_after = storage_files(storage_root);
  check(files_after.size() == files_before_stop.size(),
    "late old-revision commands create no new file");

  replay.stop();
  (void)edge_import_manager::instance().list(k_camera_id);
  server->Shutdown();
  std::filesystem::remove_all(work_root);
  if (g_failures != 0)
  {
    std::cerr << g_failures << " check(s) failed\n";
    return 1;
  }
  std::cout << "all checks passed\n";
  return 0;
}
