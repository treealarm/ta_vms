#pragma once

#include <chrono>
#include <cstdint>

enum class recording_policy_mode : std::uint8_t
{
  off,
  continuous,
  prealarm
};

inline const char* recording_policy_mode_name(recording_policy_mode mode)
{
  switch (mode)
  {
    case recording_policy_mode::off:        return "off";
    case recording_policy_mode::continuous: return "continuous";
    case recording_policy_mode::prealarm:   return "prealarm";
  }
  return "unknown";
}

struct recording_policy_spec
{
  recording_policy_mode mode = recording_policy_mode::off;
  std::chrono::seconds segment_len{60};
};
