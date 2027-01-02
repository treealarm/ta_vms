#pragma once

#include <chrono>
#include <compare>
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

  bool operator==(const recording_policy_spec&) const = default;
};

// Monotonic version of a stream's local recording decision (plan 47e §1). Ordered lexicographically
// by assignment revision, declarative generation and the per-stream runtime counter.
struct recording_decision_version
{
  std::uint64_t assignment_revision = 0;
  std::uint64_t generation = 0;
  std::uint64_t runtime_counter = 0;

  auto operator<=>(const recording_decision_version&) const = default;
};

// True when an announced decision may replace the applied one: a strictly newer version, or the
// same version with the same policy. An older result, or a same-version conflicting one, never
// overwrites the newer decision (plan 47e §1).
inline bool recording_decision_accepted(
  const recording_decision_version& applied_version,
  const recording_policy_spec& applied_policy,
  const recording_decision_version& incoming_version,
  const recording_policy_spec& incoming_policy)
{
  if (incoming_version > applied_version)
    return true;
  if (incoming_version < applied_version)
    return false;
  return incoming_policy == applied_policy;
}
