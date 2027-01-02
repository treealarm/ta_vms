// Pins the recording-policy precedence that video_srv applies to a stream before plan 47e moves
// the decision to local VmsCfg: recordable=false always off, an open schedule window continuous,
// then override profile, then base profile. The decision must not drift while the owner changes.

#include <cstdlib>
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

void expect_mode(
  const vms::cfg::CameraStream& stream,
  bool schedule_active,
  recording_policy_mode expected,
  const std::string& what)
{
  const auto policy = proto_mapper::recording_policy_for_stream(stream, schedule_active);
  expect(policy.mode == expected, what);
}

vms::cfg::RecordingProfile profile(vms::cfg::RecordingMode mode, uint32_t segment_seconds)
{
  vms::cfg::RecordingProfile p;
  p.set_mode(mode);
  p.set_segment_seconds(segment_seconds);
  return p;
}

}  // namespace

int main()
{
  // A stream not available for recording never records, even inside an open schedule window.
  {
    vms::cfg::CameraStream stream;
    stream.set_recordable(false);
    *stream.mutable_recording_profile() = profile(vms::cfg::RECORDING_CONTINUOUS, 60);
    expect_mode(stream, true, recording_policy_mode::off, "recordable=false + open window");
  }

  // An open window forces continuous over a manual or alarm override.
  {
    vms::cfg::CameraStream stream;
    *stream.mutable_override_profile() = profile(vms::cfg::RECORDING_PREALARM, 15);
    *stream.mutable_recording_profile() = profile(vms::cfg::RECORDING_OFF, 60);
    expect_mode(stream, true, recording_policy_mode::continuous, "open window overrides profile");
    expect_mode(stream, false, recording_policy_mode::prealarm, "override wins outside window");
  }

  // An override profile wins over the base profile even when it says off.
  {
    vms::cfg::CameraStream stream;
    *stream.mutable_override_profile() = profile(vms::cfg::RECORDING_OFF, 5);
    *stream.mutable_recording_profile() = profile(vms::cfg::RECORDING_CONTINUOUS, 60);
    expect_mode(stream, false, recording_policy_mode::off, "override off wins over base continuous");
  }

  // Base profile applies when no override is present; prealarm keeps its segment length.
  {
    vms::cfg::CameraStream stream;
    *stream.mutable_recording_profile() = profile(vms::cfg::RECORDING_PREALARM, 20);
    const auto policy = proto_mapper::recording_policy_for_stream(stream, false);
    expect(policy.mode == recording_policy_mode::prealarm, "base prealarm");
    expect(policy.segment_len == std::chrono::seconds(20), "prealarm segment from base profile");
  }

  // No profile and no override means off.
  {
    vms::cfg::CameraStream stream;
    expect_mode(stream, false, recording_policy_mode::off, "no profile means off");
  }

  if (failures > 0)
    return 1;
  std::cout << "ok recording policy precedence\n";
  return 0;
}
