// Regression for a trashed camera whose open segment closes while VmsFs is unavailable (plan 47d
// review card 07): the closed rev1 clip fact is written to the durable outbox, survives a
// video_srv process restart, and is retried with the same path and old revision once VmsFs
// returns. The real camera manager, file reader, segment writer and fs_client run against a
// recording FsService whose mode switches from retryable to success. The shell driver generates
// the H.264 file source and keeps the server process alive across the client restart.
#include <chrono>
#include <cstdlib>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <mutex>
#include <sstream>
#include <string>
#include <thread>
#include <vector>

#include <grpcpp/grpcpp.h>

#include "camera_manager.h"
#include "grpc_layer/fs_client.h"
#include "logger/logger.h"
#include "vms_fs.grpc.pb.h"

namespace {

const char* const k_camera_id = "22222222-2222-2222-2222-222222222222";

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

class RecordingFsService final : public vms::fs::FsService::Service
{
public:
  RecordingFsService(std::string mode_file, std::string record_file, std::string storage_root)
    : m_mode_file(std::move(mode_file))
    , m_record_file(std::move(record_file))
    , m_storage_root(std::move(storage_root))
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
    const auto mode = read_file(m_mode_file);
    const bool success = mode == "success";
    std::ostringstream line;
    line << (success ? "success" : "retryable") << '\t';
    if (request->has_clip())
    {
      line << request->clip().camera_id() << '\t'
           << request->clip().file_path() << '\t'
           << request->clip().assignment_revision() << '\t'
           << (request->clip().has_end_ts() ? "closed" : "open") << '\t'
           << request->clip().size_bytes();
    }
    append_line(m_record_file, line.str());
    if (success)
    {
      response->set_status(vms::fs::OperationStatus::SUCCESS);
      response->set_clip_uid("33333333-3333-3333-3333-333333333333");
    }
    else
    {
      response->set_status(vms::fs::OperationStatus::RETRYABLE_FAILURE);
      response->set_message("VmsFs unavailable in the test");
    }
    return grpc::Status::OK;
  }

private:
  std::string m_mode_file;
  std::string m_record_file;
  std::string m_storage_root;
};

std::string outbox_path(const std::string& storage_root)
{
  return (std::filesystem::path(storage_root) / ".fs_ingest_outbox.jsonl").string();
}

bool outbox_has_camera(const std::string& storage_root)
{
  std::ifstream in(outbox_path(storage_root), std::ios::binary);
  if (!in)
    return false;
  std::string line;
  while (std::getline(in, line))
  {
    if (line.find(k_camera_id) != std::string::npos)
      return true;
  }
  return false;
}

int run_record(const std::string& port, const std::string& clip_path,
  const std::string& storage_root)
{
  setenv("DAPR_GRPC_PORT", port.c_str(), 1);
  setenv("VMS_STORAGE_BASE_PATH", storage_root.c_str(), 1);
  setenv("APP_ID", "node-trash", 1);
  if (std::getenv("VMS_LOG_PATH"))
    logger::instance().init("assignment_trash_outbox_test");
  fs_client::set_fs_app_id("vmsfs");
  camera_manager manager;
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
  if (!manager.configure_camera(k_camera_id, "", "", streams, error, 1))
  {
    std::cerr << "configure_camera failed: " << error << "\n";
    return 1;
  }
  const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(15);
  bool opened = false;
  while (std::chrono::steady_clock::now() < deadline)
  {
    for (const auto& state : manager.list_stream_states())
    {
      if (!state.current_segment.empty())
        opened = true;
    }
    if (opened)
      break;
    std::this_thread::sleep_for(std::chrono::milliseconds(50));
  }
  if (!opened)
  {
    std::cerr << "segment did not open\n";
    return 1;
  }
  std::this_thread::sleep_for(std::chrono::milliseconds(600));
  if (!manager.remove_camera(k_camera_id))
  {
    std::cerr << "remove_camera failed\n";
    return 1;
  }
  // Wait for the close fact to reach the durable outbox; the retryable server keeps it there.
  const auto outbox_deadline = std::chrono::steady_clock::now() + std::chrono::seconds(10);
  while (std::chrono::steady_clock::now() < outbox_deadline)
  {
    if (outbox_has_camera(storage_root))
      break;
    std::this_thread::sleep_for(std::chrono::milliseconds(50));
  }
  manager.stop_all();
  if (!outbox_has_camera(storage_root))
  {
    std::cerr << "closed clip fact was not persisted to the outbox\n";
    return 1;
  }
  return 0;
}

int run_retry(const std::string& port, const std::string& storage_root)
{
  setenv("DAPR_GRPC_PORT", port.c_str(), 1);
  setenv("VMS_STORAGE_BASE_PATH", storage_root.c_str(), 1);
  setenv("APP_ID", "node-trash", 1);
  if (std::getenv("VMS_LOG_PATH"))
    logger::instance().init("assignment_trash_outbox_test");
  fs_client::set_fs_app_id("vmsfs");
  // Constructing the client loads the persisted outbox and retries it against the FsService that
  // is now answering success.
  fs_client::instance();
  if (!fs_client::instance().wait_for_camera_ingest(k_camera_id, std::chrono::seconds(15)))
  {
    std::cerr << "outbox did not drain after FsService returned\n";
    return 1;
  }
  return 0;
}

}  // namespace

int main(int argc, char** argv)
{
  const std::string command = argc > 1 ? argv[1] : "";
  if (command == "server")
  {
    if (argc < 6)
    {
      std::cerr << "usage: server <port> <mode-file> <record-file> <storage-root>\n";
      return 2;
    }
    RecordingFsService service(argv[3], argv[4], argv[5]);
    grpc::ServerBuilder builder;
    builder.AddListeningPort(
      std::string("127.0.0.1:") + argv[2], grpc::InsecureServerCredentials());
    builder.RegisterService(&service);
    auto server = builder.BuildAndStart();
    if (!server)
    {
      std::cerr << "failed to start recording FsService\n";
      return 2;
    }
    server->Wait();
    return 0;
  }
  if (command == "record")
  {
    if (argc != 5)
    {
      std::cerr << "usage: record <port> <clip-path> <storage-root>\n";
      return 2;
    }
    return run_record(argv[2], argv[3], argv[4]);
  }
  if (command == "retry")
  {
    if (argc != 4)
    {
      std::cerr << "usage: retry <port> <storage-root>\n";
      return 2;
    }
    return run_retry(argv[2], argv[3]);
  }
  std::cerr << "usage: server <port> <mode-file> <record-file> <storage-root> | "
               "record <port> <clip-path> <storage-root> | retry <port> <storage-root>\n";
  return 2;
}
