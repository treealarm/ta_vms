// Regression for camera assignment revisions on the file-source recording path (plan 47d review
// card 07): a skipped generation (rev1 -> rev3) must close the open rev1 segment exactly once and
// replace the stream so new segments carry rev3 even when the URL is unchanged. Removing the
// camera afterwards closes the rev3 segment exactly once. The real camera manager, file reader,
// segment writer and fs ingest client run against a recording FsService; the shell driver
// creates the H.264 file source.
#include <chrono>
#include <condition_variable>
#include <cstdlib>
#include <filesystem>
#include <format>
#include <iostream>
#include <mutex>
#include <string>
#include <thread>
#include <vector>

#include <grpcpp/grpcpp.h>

#include "camera_manager.h"
#include "grpc_layer/fs_client.h"
#include "logger/logger.h"
#include "vms_fs.grpc.pb.h"

namespace {

struct ingest_event
{
  std::string file_path;
  std::uint64_t assignment_revision = 0;
  bool closed = false;
};

class RecordingFsService final : public vms::fs::FsService::Service
{
public:
  explicit RecordingFsService(std::string storage_root)
    : m_storage_root(std::move(storage_root))
  {
  }

  grpc::Status GetCameraStorage(
    grpc::ServerContext*,
    const vms::fs::GetCameraStorageRequest*,
    vms::fs::GetCameraStorageResponse* response) override
  {
    auto* storage = response->add_storages();
    storage->set_storage_id("storage-1");
    storage->set_root_path(m_storage_root);
    return grpc::Status::OK;
  }

  grpc::Status IngestClip(
    grpc::ServerContext*,
    const vms::fs::IngestClipRequest* request,
    vms::fs::OperationStatus* response) override
  {
    ingest_event event;
    if (request->has_clip())
    {
      event.file_path = request->clip().file_path();
      event.assignment_revision = request->clip().assignment_revision();
      event.closed = request->clip().has_end_ts();
    }
    {
      std::lock_guard lock(m_mutex);
      m_events.push_back(event);
    }
    m_cv.notify_all();
    response->set_status(vms::fs::OperationStatus::SUCCESS);
    response->set_clip_uid("00000000-0000-0000-0000-000000000001");
    return grpc::Status::OK;
  }

  std::vector<ingest_event> events()
  {
    std::lock_guard lock(m_mutex);
    return m_events;
  }

  bool wait_until(const std::function<bool(const std::vector<ingest_event>&)>& predicate,
    std::chrono::milliseconds timeout)
  {
    std::unique_lock lock(m_mutex);
    return m_cv.wait_for(lock, timeout, [&] { return predicate(m_events); });
  }

private:
  std::string m_storage_root;
  std::mutex m_mutex;
  std::condition_variable m_cv;
  std::vector<ingest_event> m_events;
};

int failures = 0;

void check(bool condition, const std::string& what)
{
  if (condition)
    std::cout << "ok   " << what << "\n";
  else
  {
    std::cout << "FAIL " << what << "\n";
    ++failures;
  }
}

std::size_t count_closed(const std::vector<ingest_event>& events, std::uint64_t revision)
{
  std::size_t count = 0;
  for (const auto& event : events)
  {
    if (event.closed && event.assignment_revision == revision)
      ++count;
  }
  return count;
}

std::string open_path(const std::vector<ingest_event>& events, std::uint64_t revision,
  const std::string& except = {})
{
  for (const auto& event : events)
  {
    if (!event.closed && event.assignment_revision == revision && event.file_path != except)
      return event.file_path;
  }
  return {};
}

std::string closed_path(const std::vector<ingest_event>& events, std::uint64_t revision)
{
  for (const auto& event : events)
  {
    if (event.closed && event.assignment_revision == revision)
      return event.file_path;
  }
  return {};
}

}  // namespace

int main(int argc, char** argv)
{
  if (argc < 4)
  {
    std::cerr << "usage: assignment_tail_test <port> <clip-path> <storage-root>\n";
    return 2;
  }
  const std::string port = argv[1];
  const std::string clip_path = argv[2];
  const std::string storage_root = argv[3];
  std::filesystem::create_directories(storage_root);
  setenv("DAPR_GRPC_PORT", port.c_str(), 1);
  setenv("VMS_STORAGE_BASE_PATH", storage_root.c_str(), 1);
  setenv("APP_ID", "node-tail", 1);
  if (std::getenv("VMS_LOG_PATH"))
    logger::instance().init("assignment_tail_test");

  RecordingFsService fs_service(storage_root);
  grpc::ServerBuilder builder;
  builder.AddListeningPort(
    "127.0.0.1:" + port, grpc::InsecureServerCredentials());
  builder.RegisterService(&fs_service);
  auto server = builder.BuildAndStart();
  if (!server)
  {
    std::cerr << "failed to start recording FsService\n";
    return 2;
  }

  fs_client::set_fs_app_id("vmsfs");
  camera_manager manager;
  const std::string camera_id = "11111111-1111-1111-1111-111111111111";
  const recording_policy_spec policy{
    .mode = recording_policy_mode::continuous,
    .segment_len = std::chrono::seconds(60),
  };
  const std::vector<camera_manager::stream_config> streams{
    camera_manager::stream_config{
      .stream_name = "main",
      .profile_token = "",
      .rtsp_url = clip_path,
      .policy = policy,
      .web_rtc = false,
    },
  };
  std::string error;
  check(manager.configure_camera(camera_id, "", "", streams, error, 1),
    "rev1 camera starts on the file source");

  const bool opened_rev1 = fs_service.wait_until(
    [](const std::vector<ingest_event>& events) { return !open_path(events, 1).empty(); },
    std::chrono::seconds(15));
  check(opened_rev1, "rev1 open-segment notification arrived");
  const auto rev1_open = open_path(fs_service.events(), 1);

  error.clear();
  check(manager.configure_camera(camera_id, "", "", streams, error, 3),
    "skipped generation rev1 -> rev3 reconfigures the camera with the same URL");
  const bool changed = fs_service.wait_until(
    [&](const std::vector<ingest_event>& events) {
      return count_closed(events, 1) == 1 && !open_path(events, 3, rev1_open).empty();
    },
    std::chrono::seconds(15));
  check(changed, "old rev1 segment closed and new rev3 segment opened");

  const auto after_change = fs_service.events();
  const auto rev1_closed = closed_path(after_change, 1);
  const auto rev3_open = open_path(after_change, 3, rev1_open);
  check(rev1_closed == rev1_open, "closed clip keeps the old path and old revision 1");
  check(!rev3_open.empty() && rev3_open != rev1_open,
    "new segment uses a new path with revision 3");

  // Give any duplicate close a chance to arrive before asserting exactly once.
  std::this_thread::sleep_for(std::chrono::milliseconds(500));
  check(count_closed(fs_service.events(), 1) == 1,
    "the old rev1 segment is closed exactly once");

  check(manager.remove_camera(camera_id), "removing the camera closes the current segment");
  const bool closed_rev3 = fs_service.wait_until(
    [](const std::vector<ingest_event>& events) { return count_closed(events, 3) == 1; },
    std::chrono::seconds(10));
  check(closed_rev3, "current rev3 segment closed once on removal");
  std::this_thread::sleep_for(std::chrono::milliseconds(300));
  check(count_closed(fs_service.events(), 3) == 1,
    "the rev3 segment is closed exactly once");

  manager.stop_all();
  server->Shutdown();
  return failures == 0 ? 0 : 1;
}
