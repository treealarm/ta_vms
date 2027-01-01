#include "mediamtx_monitor.h"

#include <format>

#include "logger/logger.h"

mediamtx_monitor::mediamtx_monitor(camera_manager& cameras, utils_client& utils,
                                   std::chrono::seconds idle_timeout)
  : m_cameras(cameras)
  , m_utils(utils)
  , m_idle_timeout(idle_timeout)
{}

mediamtx_monitor::~mediamtx_monitor()
{
  stop();
}

void mediamtx_monitor::start()
{
  m_stop = false;
  m_thread = std::thread(&mediamtx_monitor::poll_loop, this);
}

void mediamtx_monitor::stop()
{
  m_stop = true;
  if (m_thread.joinable())
    m_thread.join();
}

void mediamtx_monitor::poll_loop()
{
  while (!m_stop)
  {
    auto streams = m_cameras.webrtc_streams_snapshot();

    // One call for the whole set. Asking per stream made the request rate — and the load it put on
    // VmsUtils, VmsCfg and the MediaMTX control API — grow with the number of published streams.
    // Assignments whose local VmsCfg row already says there is no usable viewer-count API do not
    // ask VmsUtils at all: a Node does not run VmsUtils, and an external/shared server's path list
    // must not be read.
    std::vector<utils_client::path_ref> refs;
    refs.reserve(streams.size());
    for (const auto& stream : streams)
    {
      if (stream->get_webrtc_config().always_on_publish())
        continue;
      refs.push_back({ stream->get_camera_id(), stream->get_stream_name() });
    }

    const auto infos = refs.empty()
      ? std::unordered_map<std::string, utils_client::path_info>{}
      : m_utils.get_mediamtx_paths(refs);

    for (const auto& stream : streams)
    {
      // GetMediaMtxPathsInfo keeps the (camera_id, stream_name) key, never a URL or physical path.
      const std::string key = stream->mediamtx_key();
      const std::string path = stream->mediamtx_path();
      const auto& publish = stream->get_webrtc_config();
      const auto info_it = infos.find(key);
      const auto info = info_it != infos.end() ? info_it->second : utils_client::path_info{};

      // No usable viewer-count API (no API, external server, or a shared server whose API does not
      // isolate stores): who is watching cannot be known, so the path is kept published for as
      // long as the camera has WebRTC enabled. That is a permanent push — its cost is logged
      // explicitly once per stream. A missing assignment was handled earlier and publishes nothing.
      if (publish.always_on_publish() || (info.answered && !info.api_configured))
      {
        const auto reason = publish.always_on_publish()
          ? publish.audience_unavailable_reason
          : (info.audience_unavailable_reason.empty()
               ? std::string("no viewer-count API")
               : info.audience_unavailable_reason);
        if (!stream->is_web_rtc_streaming())
        {
          std::string err;
          if (stream->start_web_rtc(err))
          {
            logger::instance().info(std::format(
              "mediamtx_monitor: started WebRTC for '{}' always-on ({}) — permanent push costs encoder and bandwidth",
              path, reason));
            m_always_on_logged.insert(path);
          }
          else
            logger::instance().warning(std::format(
              "mediamtx_monitor: failed to start WebRTC for '{}': {}", path, err));
        }
        else if (m_always_on_logged.insert(path).second)
        {
          logger::instance().info(std::format(
            "mediamtx_monitor: WebRTC for '{}' stays published always-on ({}) — permanent push costs encoder and bandwidth",
            path, reason));
        }
        continue;
      }

      // Nothing was learned this round — VmsUtils or the API is unreachable. Silence is not an
      // answer about viewers, so the stream is left exactly as it is.
      if (!info.answered)
        continue;


      // From here on viewers are knowable, so publishing follows them.
      if (info.readers > 0)
      {
        m_last_active[path] = std::chrono::steady_clock::now();

        if (!stream->is_web_rtc_streaming())
        {
          std::string err;
          if (stream->start_web_rtc(err))
            logger::instance().info(std::format(
              "mediamtx_monitor: started WebRTC for '{}' ({} viewer(s))", path, info.readers));
          else
            logger::instance().warning(std::format("mediamtx_monitor: failed to start WebRTC for '{}': {}", path, err));
        }
        continue;
      }

      // Nobody is watching. A stopped stream stays stopped: MediaMTX creates the path as soon as a
      // viewer asks for it, that shows up as a reader here, and publishing starts on the next poll.
      // Starting it now instead — which is what this used to do — put the stream straight back into
      // the idle timeout and produced an endless start/stop cycle, burning an encoder on a picture
      // nobody was looking at while still leaving gaps when the path was down.
      if (!stream->is_web_rtc_streaming())
      {
        m_last_active.erase(path);
        continue;
      }

      auto it = m_last_active.find(path);
      if (it == m_last_active.end())
      {
        // Publishing but never yet watched: start the idle clock now rather than treat the stream
        // as already past the timeout.
        m_last_active[path] = std::chrono::steady_clock::now();
        continue;
      }

      if (std::chrono::steady_clock::now() - it->second >= m_idle_timeout)
      {
        std::string err;
        if (stream->stop_web_rtc(err))
        {
          m_last_active.erase(it);
          logger::instance().info(std::format("mediamtx_monitor: stopped WebRTC for '{}' (idle)", path));
        }
        else
        {
          logger::instance().warning(std::format("mediamtx_monitor: failed to stop WebRTC for '{}': {}", path, err));
        }
      }
    }

    for (int i = 0; i < k_poll_interval.count() * 10 && !m_stop; ++i)
      std::this_thread::sleep_for(std::chrono::milliseconds(100));
  }
}
