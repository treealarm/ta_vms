using System;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Vms.Cfg;
using VmsMap.Adapter;
using VmsMap.Db;
using Xunit;

namespace VmsMap.Tests;

// A manifest's states become rows of the dictionary every node is drawn from: the class decides
// the colour and whether the state aggregates into ALARM. A code the kind does not declare is
// UNKNOWN, never invented.
public class DeviceStateDictionaryTests
{
  private const string NormalClass = "normal";
  private const string WarningClass = "warning";
  private const string AlarmClass = "alarm";
  private const string OkState = "TEST_SENSOR_OK";
  private const string OpenState = "TEST_SENSOR_OPEN";
  private const string AlarmState = "TEST_SENSOR_ALARM";
  private const string UndeclaredState = "NOT_DECLARED";

  private static VmsMapDbContext Create() =>
    new(new DbContextOptionsBuilder<VmsMapDbContext>()
      .UseInMemoryDatabase(Guid.NewGuid().ToString("N"))
      .Options);

  private static DeviceKindDescriptor Descriptor(params (string Code, string Class)[] states)
  {
    var descriptor = new DeviceKindDescriptor { Kind = "test_sensor", Integration = "test" };
    descriptor.States.AddRange(states.Select(s => new StateDescriptor { Code = s.Code, Class = s.Class }));
    return descriptor;
  }

  [Fact]
  public async Task DeclaredStatesAreMaterializedOnceWithTheirClass()
  {
    await using var db = Create();
    var dictionary = new DeviceStateDictionary(db);
    var descriptor = Descriptor(
      (OkState, NormalClass), (OpenState, WarningClass), (AlarmState, AlarmClass));

    await dictionary.MaterializeAsync(descriptor, default);
    await dictionary.MaterializeAsync(descriptor, default);

    var states = await db.ObjectStateDescriptions.AsNoTracking()
      .Where(d => d.state == OkState || d.state == OpenState || d.state == AlarmState)
      .ToDictionaryAsync(d => d.state);

    Assert.False(states[OkState].alarm);
    Assert.False(states[OpenState].alarm);
    Assert.True(states[AlarmState].alarm);
    Assert.Equal(DeviceStateDictionary.Describe(WarningClass).Color, states[OpenState].state_color);
  }

  [Fact]
  public void ADeclaredCodeResolvesAndAnythingElseIsUnknown()
  {
    var descriptor = Descriptor((OpenState, WarningClass));

    Assert.Equal(OpenState, DeviceStateDictionary.Resolve(descriptor, OpenState));
    Assert.Equal(DeviceStateDictionary.Unknown, DeviceStateDictionary.Resolve(descriptor, UndeclaredState));
    Assert.Equal(DeviceStateDictionary.Unknown, DeviceStateDictionary.Resolve(descriptor, null));
  }

  [Fact]
  public void TheConnectionLossStateComesFromTheKindOrIsOffline()
  {
    var declared = Descriptor((OkState, NormalClass));
    declared.ConnectionLossState = "DISCONNECTED";

    Assert.Equal("DISCONNECTED", DeviceStateDictionary.ConnectionLoss(declared));
    Assert.Equal(
      DeviceStateDictionary.Offline,
      DeviceStateDictionary.ConnectionLoss(Descriptor((OkState, NormalClass))));
  }
}
