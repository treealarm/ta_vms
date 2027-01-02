using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using VmsJournal;
using VmsMap.Clients;
using VmsMap.Db;
using VmsMap.Domain;
using VmsMap.Domain.Arming;
using VmsMap.Domain.ExecutableSlice;
using Xunit;

namespace VmsMap.Tests;

// Plan 47e §2.1: the executable arming plan is the effective armed answer and every boundary at
// which a deadline rewrites it, including exclusions carried by ancestors and their restore_mode.
public class ArmingPlanTests
{
  private const string CameraId = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";
  private const string InputToken = "input1";
  private const string CameraSubjectId = "camera-object";
  private const string InputSubjectId = "input-object";
  private const string BuildingId = "building";
  private const string FloorId = "floor";
  private static readonly DateTime Start = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);
  private static readonly DateTime FirstDeadline = Start.AddMinutes(10);
  private static readonly DateTime SecondDeadline = Start.AddMinutes(30);

  private static ArmingPlanSubjectRow CameraSubject(string mode = ArmMode.Inherit,
    DateTime? until = null, string? restore = null) =>
    new(CameraSubjectId, DeviceObjectId.CameraSource, CameraId,
      DeviceObjectId.DevicePart, string.Empty, mode, until, restore);

  private static ArmingPlanSubjectRow InputSubject(string mode = ArmMode.Inherit,
    DateTime? until = null, string? restore = null) =>
    new(InputSubjectId, DeviceObjectId.CameraSource, CameraId,
      DeviceObjectId.DigitalInputPart, InputToken, mode, until, restore);

  private static ArmingPlanContainerRow Container(
    string objectId, bool? armed = null, DateTime? until = null, string? restore = null) =>
    new(objectId, armed, until, restore);

  private static MapSliceArmingPlan Build(
    IReadOnlyList<ArmingPlanSubjectRow> subjects,
    IReadOnlyList<ArmingPlanContainerRow>? chain = null,
    bool cameraFlag = false)
  {
    var chains = new Dictionary<string, IReadOnlyList<ArmingPlanContainerRow>>(StringComparer.Ordinal)
    {
      [CameraId] = chain ?? [],
    };
    var flags = new Dictionary<string, bool>(StringComparer.Ordinal) { [CameraId] = cameraFlag };
    return ArmingPlanBuilder.Build(subjects, chains, flags);
  }

  [Fact]
  public void AnExplicitDisarmWithADeadlineRestoresItsOwnModeAtThatBoundary()
  {
    var plan = Build([CameraSubject(ArmMode.Disarmed, FirstDeadline, ArmMode.Armed)]);

    var subject = Assert.Single(plan.Subjects);
    Assert.False(subject.Armed);
    Assert.Equal(ArmMode.Disarmed, subject.Mode);
    Assert.Equal(EffectiveArmingResolver.Explicit, subject.Source);
    Assert.Equal(FirstDeadline, subject.BypassUntil);

    var transition = Assert.Single(plan.Transitions);
    Assert.Equal(CameraSubjectId, transition.ObjectId);
    Assert.Equal(FirstDeadline, transition.At);
    Assert.True(transition.Armed);
    Assert.Equal(ArmMode.Armed, transition.Mode);
    Assert.Equal(EffectiveArmingResolver.Explicit, transition.Source);
    Assert.Equal([CameraSubjectId], transition.ReasonObjectIds);
  }

  [Fact]
  public void AnAncestorBypassRestoringInheritRevealsItsParentArmedState()
  {
    // The floor is a timed hole in the armed building. When the floor's exclusion ends the row
    // disappears and the camera inherits the building's armed state.
    var plan = Build(
      [CameraSubject()],
      [
        Container(FloorId, armed: false, until: FirstDeadline, restore: ArmMode.Inherit),
        Container(BuildingId, armed: true),
      ]);

    var subject = Assert.Single(plan.Subjects);
    Assert.False(subject.Armed);
    Assert.Equal(FloorId, subject.SourceObjectId);

    var transition = Assert.Single(plan.Transitions);
    Assert.Equal(FirstDeadline, transition.At);
    Assert.True(transition.Armed);
    Assert.Equal(EffectiveArmingResolver.Space, transition.Source);
    Assert.Equal(BuildingId, transition.SourceObjectId);
    Assert.Equal([FloorId], transition.ReasonObjectIds);
  }

  [Fact]
  public void NestedDeadlinesApplyInOrderAndOnlyAnEffectiveChangeBecomesATransition()
  {
    // Building's exclusion ends first, but the floor is still disarmed, so nothing changes yet.
    // When the floor's own deadline ends it returns to inherit and the building is armed by then.
    var plan = Build(
      [CameraSubject()],
      [
        Container(FloorId, armed: false, until: SecondDeadline, restore: ArmMode.Inherit),
        Container(BuildingId, armed: false, until: FirstDeadline, restore: ArmMode.Armed),
      ]);

    Assert.False(Assert.Single(plan.Subjects).Armed);
    var transition = Assert.Single(plan.Transitions);
    Assert.Equal(SecondDeadline, transition.At);
    Assert.True(transition.Armed);
    Assert.Equal(BuildingId, transition.SourceObjectId);
    Assert.Equal([FloorId], transition.ReasonObjectIds);
  }

  [Fact]
  public void AnInputWithoutASpaceRowFollowsTheCameraFlagWhileTheCameraItselfIsOff()
  {
    var plan = Build(
      [CameraSubject(), InputSubject()],
      chain: [Container(FloorId)],
      cameraFlag: true);

    var camera = plan.Subjects.Single(s => s.ObjectId == CameraSubjectId);
    Assert.False(camera.Armed);
    Assert.Equal(EffectiveArmingResolver.None, camera.Source);

    var input = plan.Subjects.Single(s => s.ObjectId == InputSubjectId);
    Assert.True(input.Armed);
    Assert.Equal(EffectiveArmingResolver.Camera, input.Source);
  }

  [Fact]
  public void AnInputsOwnDeadlineRestoresInheritIntoTheSpaceAboveIt()
  {
    var plan = Build(
      [InputSubject(ArmMode.Disarmed, FirstDeadline, ArmMode.Inherit)],
      [Container(FloorId, armed: true)]);

    Assert.False(Assert.Single(plan.Subjects).Armed);
    var transition = Assert.Single(plan.Transitions);
    Assert.Equal(FirstDeadline, transition.At);
    Assert.True(transition.Armed);
    Assert.Equal(EffectiveArmingResolver.Space, transition.Source);
    Assert.Equal(FloorId, transition.SourceObjectId);
    Assert.Equal([InputSubjectId], transition.ReasonObjectIds);
  }

  [Fact]
  public async Task TheInitialPlanAgreesWithTheEffectiveArmingResolver()
  {
    var options = new DbContextOptionsBuilder<VmsMapDbContext>()
      .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
      .Options;
    await using var db = new VmsMapDbContext(options);
    var map = new MapDb(db);
    var stateService = new StateService(db);
    var states = new StatesUpdateService(stateService, map, db);
    var levels = new LevelService(db);
    var tracks = new TracksUpdateService(map, new TrackService(db, levels), new GeoService(db, levels));
    var updates = new MapUpdateService(db, map, tracks, states);
    var nodes = TestWiring.DeviceNodes(db, map, updates);
    var store = TestWiring.ObjectSettings(db);
    var cameraState = new TestCameraState(true);
    var resolver = new EffectiveArmingResolver(db, store, cameraState);

    var inputId = (await nodes.EnsureAsync(
      DeviceObjectId.CameraSource, CameraId, DeviceObjectId.DigitalInputPart, InputToken,
      default))!;
    var building = new BaseMarkerDTO { id = Guid.NewGuid().ToString(), name = BuildingId };
    var floor = new BaseMarkerDTO
    {
      id = Guid.NewGuid().ToString(), name = FloorId, parent_id = building.id,
    };
    await map.UpdateHierarchyAsync([building, floor]);
    var replica = new BaseMarkerDTO
    {
      id = Guid.NewGuid().ToString(),
      name = "camera",
      parent_id = floor.id,
      owner_id = CameraObjectId.For(CameraId),
    };
    await map.UpdateHierarchyAsync([replica]);
    db.DevicePlacements.Add(new DBDevicePlacement
    {
      object_id = Guid.Parse(replica.id!), device_id = CameraId, is_reference = true,
    });
    db.ObjectArming.AddRange(
      new DBObjectArming
      {
        object_id = Guid.Parse(building.id!), armed = true,
        bypass_until = SecondDeadline, restore_mode = ArmMode.Inherit,
      },
      new DBObjectArming
      {
        object_id = Guid.Parse(floor.id!), armed = false,
        bypass_until = FirstDeadline, restore_mode = ArmMode.Inherit,
      });
    await db.SaveChangesAsync();
    await store.SetArmingAsync(
      inputId, ArmMode.Disarmed, FirstDeadline, ArmMode.Armed, default);

    var subjects = new List<ArmingPlanSubjectRow>
    {
      new(DeviceObjectId.ForCamera(CameraId),
        DeviceObjectId.CameraSource, CameraId, DeviceObjectId.DevicePart, string.Empty,
        ArmMode.Inherit, null, null),
      new(inputId, DeviceObjectId.CameraSource, CameraId, DeviceObjectId.DigitalInputPart,
        InputToken, ArmMode.Disarmed, FirstDeadline, ArmMode.Armed),
    };
    var chains = new Dictionary<string, IReadOnlyList<ArmingPlanContainerRow>>(StringComparer.Ordinal)
    {
      [CameraId] =
      [
        new ArmingPlanContainerRow(floor.id!, false, FirstDeadline, ArmMode.Inherit),
        new ArmingPlanContainerRow(building.id!, true, SecondDeadline, ArmMode.Inherit),
      ],
    };
    var flags = new Dictionary<string, bool>(StringComparer.Ordinal) { [CameraId] = true };
    var plan = ArmingPlanBuilder.Build(subjects, chains, flags);

    foreach (var subject in plan.Subjects)
    {
      var resolved = await resolver.ResolveAsync(subject.ObjectId, default);
      Assert.NotNull(resolved);
      Assert.Equal(resolved!.Armed, subject.Armed);
      Assert.Equal(resolved.Mode, subject.Mode);
      Assert.Equal(resolved.Source, subject.Source);
      Assert.Equal(resolved.SourceObjectId, subject.SourceObjectId);
      Assert.Equal(resolved.Bypassed, subject.Bypassed);
    }
  }
}
