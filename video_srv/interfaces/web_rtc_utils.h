#pragma once

#include <cctype>
#include <iomanip>
#include <sstream>
#include <string>

namespace webrtc_rtsp_detail
{
  // Percent-encode everything that is not unreserved, so a password containing ':', '@' or '/'
  // cannot break the authority apart.
  inline std::string encode_userinfo(const std::string& raw)
  {
    std::ostringstream out;
    out << std::hex << std::uppercase << std::setfill('0');
    for (unsigned char c : raw)
    {
      if (std::isalnum(c) || c == '-' || c == '_' || c == '.' || c == '~')
        out << c;
      else
        out << '%' << std::setw(2) << static_cast<int>(c);
    }
    return out.str();
  }

  inline std::string with_userinfo(std::string base, const std::string& user, const std::string& pass)
  {
    if (user.empty())
      return base;

    const auto scheme_end = base.find("://");
    if (scheme_end == std::string::npos)
      return base;

    const auto authority_start = scheme_end + 3;
    const auto authority_end = base.find('/', authority_start);
    const auto authority = base.substr(authority_start, authority_end - authority_start);
    if (authority.find('@') != std::string::npos)
      return base;

    const auto encoded_user = encode_userinfo(user);
    const auto encoded_pass = pass.empty() ? std::string{} : ":" + encode_userinfo(pass);
    base.insert(authority_start, encoded_user + encoded_pass + "@");
    return base;
  }
}

// How this stream is published to MediaMTX for WebRTC viewing. The settings come from the same
// place -- the router row in VmsCfg -- and are passed together so that neither can be given
// without the other, and so that two adjacent bools never end up in one signature.
struct webrtc_publish_config
{
  // The MediaMTX RTSP push target assigned to the camera (explicit override or node default).
  // Empty means confirmed absence of an assignment: nothing is published and no environment
  // fallback is substituted.
  std::string rtsp_push_url;
  // Re-encode HEVC to H.264 before publishing. False means the camera's own H.265 is passed
  // through, which MediaMTX carries over WebRTC to any browser that can decode it.
  bool transcode_hevc = false;
  // Assigned path prefix from VmsCfg: empty for a dedicated server (`<camera_id>/<stream_name>`),
  // the Site's durable id for a server shared between Sites
  // (`<site_id>/<camera_id>/<stream_name>`). Every producer and consumer builds the physical path
  // with the same rule.
  std::string path_prefix;
  // Non-empty when this assignment has no usable viewer-count API (an external server, a shared
  // server whose path list cannot isolate stores, or a server with no API port). The stream is
  // then published continuously with the reason logged explicitly, without querying VmsUtils; the
  // Node does not run VmsUtils, so this local VmsCfg answer is what selects the no-API mode there.
  std::string audience_unavailable_reason;

  bool always_on_publish() const { return !audience_unavailable_reason.empty(); }

  bool operator==(const webrtc_publish_config&) const = default;
};

inline std::string resolve_mediamtx_path(
  const std::string& path_prefix,
  const std::string& camera_id,
  const std::string& stream_name)
{
  std::string prefix = path_prefix;
  while (!prefix.empty() && prefix.front() == '/')
    prefix.erase(prefix.begin());
  while (!prefix.empty() && prefix.back() == '/')
    prefix.pop_back();
  std::string result = prefix.empty() ? camera_id : prefix + "/" + camera_id;
  if (!stream_name.empty())
    result += "/" + stream_name;
  return result;
}

// Build the RTSP push URL for a given camera/stream from an assigned base URL.
// Returns empty when there is no assignment, so callers can refuse to publish instead of
// falling back to a reserved address.
//
// Credentials, when required, are already carried by the configured router's base URL.
// libavformat's RTSP muxer reads them from the URL; keep the result out of logs.
inline std::string resolve_webrtc_rtsp_push_url(
  const webrtc_publish_config& publish,
  const std::string& camera_id,
  const std::string& stream_name)
{
  if (publish.rtsp_push_url.empty())
    return {};

  std::string base = publish.rtsp_push_url;
  if (base.back() != '/')
    base.push_back('/');

  return base + resolve_mediamtx_path(publish.path_prefix, camera_id, stream_name);
}
