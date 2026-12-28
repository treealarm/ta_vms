#pragma once

#include <cstdlib>
#include <cstring>
#include <string>

#include <grpcpp/grpcpp.h>

// Dapr API/app token helpers shared by the C++ services (video_srv and roitrc). When
// DAPR_API_TOKEN is set, every call to the local sidecar must carry the same value in the
// "dapr-api-token" metadata; when APP_API_TOKEN is set, every callback from the sidecar must
// carry it. Both are no-ops when unset, keeping existing dev/legacy runs unchanged.
namespace dapr_auth {

inline std::string env_value(const char* key)
{
  const char* value = std::getenv(key);
  return value && *value ? std::string(value) : std::string();
}

inline bool constant_time_equal(const std::string& left, const std::string& right)
{
  if (left.size() != right.size()) return false;
  unsigned char diff = 0;
  for (std::size_t i = 0; i < left.size(); ++i)
    diff |= static_cast<unsigned char>(left[i] ^ right[i]);
  return diff == 0;
}

inline void add_api_token(grpc::ClientContext& context)
{
  const std::string token = env_value("DAPR_API_TOKEN");
  if (!token.empty()) context.AddMetadata("dapr-api-token", token);
}

inline grpc::Status check_app_token(grpc::ServerContext* context)
{
  const std::string expected = env_value("APP_API_TOKEN");
  if (expected.empty()) return grpc::Status::OK;
  if (!context)
    return grpc::Status(grpc::StatusCode::UNAUTHENTICATED, "dapr-api-token is required");
  const auto metadata = context->client_metadata();
  const auto range = metadata.equal_range("dapr-api-token");
  for (auto it = range.first; it != range.second; ++it)
  {
    const std::string presented(it->second.data(), it->second.size());
    if (constant_time_equal(presented, expected)) return grpc::Status::OK;
  }
  return grpc::Status(grpc::StatusCode::UNAUTHENTICATED,
    "missing or invalid dapr-api-token");
}

} // namespace dapr_auth
