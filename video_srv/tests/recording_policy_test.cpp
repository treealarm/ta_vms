// verifies video_srv applies the effective recording decision computed by local VmsCfg
// (plan 47e §1): the executor maps the announced mode and segment length and never recomputes
// the precedence from raw profiles.

#include <chrono>
#include <iostream>
#include <string>

#include "grpc_layer/proto_mapper.h"
#include "vms_cfg.pb.h"

namespace {

int failures = 0;

void expect(bool condition, const std::string& what)
{
  if (!condition)
  {
    std::cerr << "FAIL: " << what << "\n";
    ++failures;
  }
}

vms::cfg::CameraStream decision(vms::cfg::RecordingMode mode, uint32_t segment)
{
  vms::cfg::CameraStream stream;
  stream.set_effective_recording_mode(mode);
  stream.set_effective_segment_seconds(segment);
  return stream;
}

}  // namespace

int main()
{
  {
    const auto policy = proto_mapper::recording_policy_for_stream(
      decision(vms::cfg::RECORDING_OFF, 0));
    expect(policy.mode == recording_policy_mode::off, "off decision");
  }
  {
    const auto policy = proto_mapper::recording_policy_for_stream(
      decision(vms::cfg::RECORDING_CONTINUOUS, 60));
    expect(policy.mode == recording_policy_mode::continuous, "continuous decision");
    expect(policy.segment_len == std::chrono::seconds(60), "continuous segment");
  }
  {
    const auto policy = proto_mapper::recording_policy_for_stream(
      decision(vms::cfg::RECORDING_PREALARM, 15));
    expect(policy.mode == recording_policy_mode::prealarm, "prealarm decision");
    expect(policy.segment_len == std::chrono::seconds(15), "prealarm segment from VmsCfg");
  }
  {
    // A missing effective segment falls back to the executor's 5-second prealarm default.
    const auto policy = proto_mapper::recording_policy_for_stream(
      decision(vms::cfg::RECORDING_PREALARM, 0));
    expect(policy.mode == recording_policy_mode::prealarm, "prealarm decision");
    expect(policy.segment_len == std::chrono::seconds(5), "prealarm default segment");
  }

  {
    // Decision version ordering: assignment, generation, runtime counter lexicographically.
    const recording_decision_version older{1, 2, 3};
    const recording_decision_version newer_runtime{1, 2, 4};
    const recording_decision_version newer_generation{1, 3, 0};
    const recording_decision_version newer_assignment{2, 0, 0};
    expect(older < newer_runtime && newer_runtime < newer_generation
        && newer_generation < newer_assignment, "decision versions order lexicographically");
    const recording_policy_spec continuous{recording_policy_mode::continuous, std::chrono::seconds(60)};
    const recording_policy_spec off{recording_policy_mode::off, std::chrono::seconds(60)};
    expect(recording_decision_accepted(older, off, newer_runtime, continuous),
      "a newer decision is accepted");
    expect(!recording_decision_accepted(older, off, older, continuous),
      "a same-version conflicting decision is rejected");
    expect(recording_decision_accepted(older, off, older, off),
      "the same decision repeated is accepted");
  }

  if (failures > 0)
    return 1;
  std::cout << "ok recording policy decision mapping\n";
  return 0;
}
