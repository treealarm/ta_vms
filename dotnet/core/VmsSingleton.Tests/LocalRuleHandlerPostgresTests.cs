using System.Text.Json;
using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Vms.Fs;
using Vms.Reactions;
using VmsDb;
using VmsJournal;
using VmsSingleton.Reactions;

namespace VmsSingleton.Tests;

/// <summary>
/// Plan 47e §3.2: the Node's local rule handler evaluates sensor/fire alarm conditions and the
/// compiled local reactions on accepted facts, records alarm start/end history even without a
/// camera, re-evaluates active contacts when effective arming changes, persists the action key
/// and cooldown before any VmsFs call, and retries a failed action with the same delivery key.
/// Needs PostgreSQL; skipped unless VMS_REACTIONS_TEST_DSN is set.
/// </summary>
public class LocalRuleHandlerPostgresTests
{
  private const string DsnVariable = "VMS_REACTIONS_TEST_DSN";
  private const string CameraId = "3f2504e0-4f89-11d3-9a0c-0305e82c3301";
  private const string InputToken = "input1";
  private const string InputObjectId = "10000000-0000-0000-0000-000000000001";
  private const string ZoneObjectId = "10000000-0000-0000-0000-000000000002";
  private const string PanelId = "panel-1";
  private const string ZoneToken = "zone1";
  private const string MembershipId = "membership-1";
  private const string AuthorityId = "authority-1";
  private const string ServerId = "node-1";
  private const string SubscriptionId = "20000000-0000-0000-0000-000000000001";
  private const int TimeoutSeconds = 30;
  private const int CooldownMs = 5000;
  private const int RuleVersion = 3;
  private static readonly DateTime Start = new(2026, 1, 2, 9, 0, 0, DateTimeKind.Utc);

  private static readonly ReactionsSourceContext Source = new(
    MembershipId, ReactionsOutbox.Producer, ServerId, AuthorityId, "link-1", 5, 3);

  private sealed class MutableClock(DateTime utcNow) : TimeProvider
  {
    public DateTime UtcNow { get; set; } = utcNow;
    public override DateTimeOffset GetUtcNow() => new(UtcNow, TimeSpan.Zero);
  }

  private sealed class FakeArming : INodeArmingStateSource
  {
    public ulong Revision { get; set; } = 1;
    public Dictionary<string, NodeArmingState> States { get; } = new(StringComparer.Ordinal);
    public event Action<IReadOnlyList<NodeArmingAppliedBoundary>>? BoundariesApplied;

    public Task<IReadOnlyDictionary<string, NodeArmingState>> GetStatesAsync(CancellationToken ct) =>
      Task.FromResult<IReadOnlyDictionary<string, NodeArmingState>>(
        new Dictionary<string, NodeArmingState>(States, StringComparer.Ordinal));

    public void ApplyBoundary(string objectId, DateTime at, bool armed)
    {
      var old = States[objectId];
      States[objectId] = old with { Armed = armed, LastExecutedBoundary = at };
      BoundariesApplied?.Invoke(
      [
        new NodeArmingAppliedBoundary(
          old.ObjectId, old.SourceKind, old.SourceId, old.PartKind, old.PartToken,
          at, armed, old.Mode, old.Source, old.SourceObjectId, old.Bypassed),
      ]);
    }
  }

  private sealed class FakeContext : ILocalRuleContextProvider
  {
    public LocalRuleContext Value { get; set; } = LocalRuleContext.Empty;
    public Task<LocalRuleContext> GetAsync(CancellationToken ct) => Task.FromResult(Value);
  }

  private sealed class RecordingRetain : ILocalRetainExecutor
  {
    public List<RetainEventRequest> Calls { get; } = [];
    public int FailuresRemaining { get; set; }

    public Task RetainEventAsync(string cameraId, RetainEventRequest request, CancellationToken ct)
    {
      Calls.Add(request.Clone());
      if (FailuresRemaining > 0)
      {
        FailuresRemaining--;
        throw new InvalidOperationException("vmsfs unavailable");
      }
      return Task.CompletedTask;
    }
  }

  private sealed class FakeSourceContext : IReactionsSourceContextProvider
  {
    public ReactionsSourceContext? Value { get; set; } = Source;

    public Task<ReactionsSourceContext?> GetAsync(CancellationToken ct) =>
      Task.FromResult(Value);
  }

  private sealed class TempDatabase : IAsyncDisposable
  {
    private TempDatabase(string name, NpgsqlDataSource source)
    {
      Name = name;
      Source = source;
    }

    public string Name { get; }
    public NpgsqlDataSource Source { get; }

    public static async Task<TempDatabase?> CreateAsync()
    {
      var dsn = Environment.GetEnvironmentVariable(DsnVariable);
      if (string.IsNullOrWhiteSpace(dsn))
        return null;
      var baseBuilder = new NpgsqlConnectionStringBuilder(dsn);
      var name = "ta_local_rule_test_" + Guid.NewGuid().ToString("N")[..12];
      var adminBuilder = new NpgsqlConnectionStringBuilder(baseBuilder.ConnectionString)
      {
        Database = "postgres", Pooling = false,
      };
      await using (var admin = new NpgsqlConnection(adminBuilder.ConnectionString))
      {
        await admin.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE {name};", admin);
        await create.ExecuteNonQueryAsync();
      }
      var dbBuilder = new NpgsqlConnectionStringBuilder(baseBuilder.ConnectionString)
      {
        Database = name, Pooling = false,
      };
      await using (var migrationSource =
                   new NpgsqlDataSourceBuilder(dbBuilder.ConnectionString).Build())
      {
        await new VmsDbMigrator(migrationSource, "VmsSingletonTest", AppContext.BaseDirectory,
          "hashtext('ta_reactions_test_migrations')").MigrateAsync();
      }
      var source = new NpgsqlDataSourceBuilder(dbBuilder.ConnectionString).Build();
      return new TempDatabase(name, source);
    }

    public async Task<long> CountAsync(string sql, params object[] values)
    {
      await using var cmd = Source.CreateCommand(sql);
      foreach (var value in values)
        cmd.Parameters.AddWithValue(value);
      return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    public async Task<object?> ScalarAsync(string sql, params object[] values)
    {
      await using var cmd = Source.CreateCommand(sql);
      foreach (var value in values)
        cmd.Parameters.AddWithValue(value);
      return await cmd.ExecuteScalarAsync();
    }

    public async ValueTask DisposeAsync()
    {
      await Source.DisposeAsync();
      var baseBuilder = new NpgsqlConnectionStringBuilder(
        Environment.GetEnvironmentVariable(DsnVariable)!);
      var adminBuilder = new NpgsqlConnectionStringBuilder(baseBuilder.ConnectionString)
      {
        Database = "postgres", Pooling = false,
      };
      await using var admin = new NpgsqlConnection(adminBuilder.ConnectionString);
      await admin.OpenAsync();
      await using var drop = new NpgsqlCommand(
        $"DROP DATABASE IF EXISTS {Name} WITH (FORCE);", admin);
      await drop.ExecuteNonQueryAsync();
    }
  }

  private static AcceptFactRequest Fact(
    string key, long seq, string? contact = null, bool polarityKnown = true, string? state = null,
    string sourceKind = "camera", string sourceId = CameraId, string partKind = "digital_input",
    string partToken = InputToken, long snapshotRevision = 0)
  {
    var request = new AcceptFactRequest
    {
      DeliveryKey = key,
      SourceKind = sourceKind,
      SourceId = sourceId,
      PartKind = partKind,
      PartToken = partToken,
      Initialized = snapshotRevision > 0,
      PolarityKnown = polarityKnown,
      ObservedAt = Timestamp.FromDateTime(Start.AddSeconds(seq == 0 ? snapshotRevision : seq)),
      Epoch = "epoch-a",
      Seq = seq,
      SnapshotRevision = snapshotRevision,
      State = state ?? string.Empty,
      ParametersJson = ByteString.CopyFromUtf8("{}"),
    };
    if (contact is not null)
      request.Contact = contact;
    return request;
  }

  private static NodeArmingState InputState(
    bool armed, bool alarmEnabled = true, string? triggerOn = SensorContacts.Closed)
  {
    return new NodeArmingState(
      InputObjectId, "camera", CameraId, "digital_input", InputToken, armed,
      "inherit", "none", string.Empty, false, null, null, alarmEnabled, triggerOn);
  }

  private static LocalRuleContext SensorContext(
    LocalReaction? reaction = null, bool includePart = true)
  {
    var parts = includePart
      ?
      [
        new LocalMapPart(InputObjectId, "camera", CameraId, "digital_input", InputToken),
      ]
      : new List<LocalMapPart>();
    var reactions = reaction is null ? new List<LocalReaction>() : [reaction];
    return new LocalRuleContext(
      reactions,
      parts.ToDictionary(p => p.IdentityKey, StringComparer.Ordinal),
      parts.ToDictionary(p => p.ObjectId, StringComparer.Ordinal));
  }

  private static LocalReaction SensorReaction(int cooldownMs = CooldownMs) => new()
  {
    SubscriptionId = SubscriptionId,
    Name = "sensor-retain",
    Version = RuleVersion,
    EventName = LocalReactionEvents.Sensor,
    ArmedCondition = "any",
    CooldownMs = cooldownMs,
    Selector = new LocalReactionSelector { CameraIds = [CameraId] },
    Actions =
    [
      new LocalReactionAction
      {
        Position = 0,
        Kind = "retain_recording",
        Parameters = JsonDocument.Parse(
          JsonSerializer.Serialize(new
          {
            cameras = new[] { CameraId },
            timeout_seconds = TimeoutSeconds,
          })).RootElement.Clone(),
      },
    ],
    Scope = LocalReactionScopes.Local,
  };

  private sealed record Harness(
    TempDatabase Db,
    ReactionsStore Store,
    LocalRuleStore RuleStore,
    FakeArming Arming,
    FakeContext Context,
    RecordingRetain Retain,
    LocalRuleHandler Handler,
    MutableClock Clock);

  private static async Task<Harness?> CreateHarnessAsync(
    LocalRuleContext context, bool armed = true, bool connected = true)
  {
    var db = await TempDatabase.CreateAsync();
    if (db is null)
      return null;
    var clock = new MutableClock(Start);
    var store = new ReactionsStore(db.Source, clock);
    var ruleStore = new LocalRuleStore(db.Source, clock);
    var arming = new FakeArming();
    arming.States[InputObjectId] = InputState(armed);
    var fakeContext = new FakeContext { Value = context };
    var retain = new RecordingRetain();
    var sourceContext = new FakeSourceContext { Value = connected ? Source : null };
    var handler = new LocalRuleHandler(
      ruleStore, arming, fakeContext, retain, sourceContext,
      NullLogger<LocalRuleHandler>.Instance, clock);
    return new Harness(db, store, ruleStore, arming, fakeContext, retain, handler, clock);
  }

  [Fact]
  public async Task SensorAlarmRecordsStartAndEndEvenWithoutACameraSubscription()
  {
    var h = await CreateHarnessAsync(SensorContext(includePart: false));
    if (h is null)
      return;

    await h.Store.AcceptFactAsync(
      Fact("fact-1", 1, contact: SensorContacts.Closed), Source, CancellationToken.None);
    await h.Handler.ProcessOnceAsync(CancellationToken.None);

    Assert.Equal(1, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_alarm WHERE active = true AND alarm_kind = 'sensor';"));
    Assert.Equal(1, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_history WHERE kind = 'alarm.started';"));
    Assert.True(await h.Db.CountAsync(
      "SELECT count(*) FROM outbound_change WHERE producer = 'vmsreactions';") >= 1);

    // An unknown polarity neither advances the contact nor clears the standing alarm.
    await h.Store.AcceptFactAsync(
      Fact("fact-2", 2, contact: null, polarityKnown: false), Source, CancellationToken.None);
    await h.Handler.ProcessOnceAsync(CancellationToken.None);
    Assert.Equal(1, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_alarm WHERE active = true;"));
    Assert.Equal(1, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_history WHERE kind = 'alarm.started';"));

    await h.Store.AcceptFactAsync(
      Fact("fact-3", 3, contact: SensorContacts.Open), Source, CancellationToken.None);
    await h.Handler.ProcessOnceAsync(CancellationToken.None);
    Assert.Equal(0, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_alarm WHERE active = true;"));
    Assert.Equal(1, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_history WHERE kind = 'alarm.ended';"));
  }

  [Fact]
  public async Task AnActiveContactRaisesWhenArmingLaterTurnsOn()
  {
    var h = await CreateHarnessAsync(SensorContext(includePart: false), armed: false);
    if (h is null)
      return;

    await h.Store.AcceptFactAsync(
      Fact("fact-1", 1, contact: SensorContacts.Closed), Source, CancellationToken.None);
    await h.Handler.ProcessOnceAsync(CancellationToken.None);
    Assert.Equal(0, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_alarm WHERE active = true;"));

    h.Arming.ApplyBoundary(InputObjectId, Start.AddMinutes(1), armed: true);
    await h.Handler.ProcessOnceAsync(CancellationToken.None);
    Assert.Equal(1, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_alarm WHERE active = true;"));
    Assert.Equal(1, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_history WHERE kind = 'alarm.started';"));
  }

  [Fact]
  public async Task FireAlarmStartsInThePanelLatchEndsOnNormAndIgnoresUnknownStates()
  {
    var h = await CreateHarnessAsync(SensorContext());
    if (h is null)
      return;

    var panelPart = new LocalMapPart(
      ZoneObjectId, "fire_panel", PanelId, "zone", ZoneToken);
    h.Context.Value = new LocalRuleContext(
      [],
      new Dictionary<string, LocalMapPart> { [panelPart.IdentityKey] = panelPart },
      new Dictionary<string, LocalMapPart> { [panelPart.ObjectId] = panelPart });

    await h.Store.AcceptFactAsync(
      Fact("fire-1", 1, state: FirePanelStates.FireAlarm,
        sourceKind: "fire_panel", sourceId: PanelId, partKind: "zone", partToken: ZoneToken),
      Source, CancellationToken.None);
    await h.Handler.ProcessOnceAsync(CancellationToken.None);
    Assert.Equal(1, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_alarm WHERE active = true AND alarm_kind = 'alarm';"));

    await h.Store.AcceptFactAsync(
      Fact("fire-2", 2, state: "UNKNOWN",
        sourceKind: "fire_panel", sourceId: PanelId, partKind: "zone", partToken: ZoneToken),
      Source, CancellationToken.None);
    await h.Handler.ProcessOnceAsync(CancellationToken.None);
    Assert.Equal(1, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_alarm WHERE active = true;"));

    await h.Store.AcceptFactAsync(
      Fact("fire-3", 3, state: FirePanelStates.Norm,
        sourceKind: "fire_panel", sourceId: PanelId, partKind: "zone", partToken: ZoneToken),
      Source, CancellationToken.None);
    await h.Handler.ProcessOnceAsync(CancellationToken.None);
    Assert.Equal(0, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_alarm WHERE active = true;"));
    Assert.Equal(1, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_history WHERE kind = 'alarm.ended' AND alarm_key LIKE 'fire:%';"));
  }

  [Fact]
  public async Task LocalSubscriptionPersistsTheActionKeyCooldownAndRetriesTheSameCall()
  {
    var h = await CreateHarnessAsync(SensorContext(SensorReaction()));
    if (h is null)
      return;
    h.Retain.FailuresRemaining = 1;

    await h.Store.AcceptFactAsync(
      Fact("fact-1", 1, contact: SensorContacts.Closed), Source, CancellationToken.None);
    await h.Handler.ProcessOnceAsync(CancellationToken.None);

    Assert.Single(h.Retain.Calls);
    var first = h.Retain.Calls[0];
    Assert.Equal(CameraId, first.CameraId);
    Assert.Equal((uint)TimeoutSeconds, first.TimeoutSeconds);
    Assert.Equal(
      $"subscription:{SubscriptionId}:{InputObjectId}",
      first.EventId);
    Assert.Equal(Start.AddSeconds(1), first.AlarmStartTs.ToDateTime());
    Assert.Equal(1, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_action WHERE trigger_id = $1 AND subscription_id = $2 AND revision = $3 AND action_position = 0 AND target = $4 AND causation_id = 'fact-1' AND scope = 'local';",
      ReactionsStore.FactUuid("fact-1").ToString("D"), SubscriptionId, RuleVersion, CameraId));
    Assert.Equal(1, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_history WHERE kind = 'reaction.action' AND scope = 'local' AND subscription_id = $1 AND rule_version = $2;",
      SubscriptionId, RuleVersion));

    // The retry reuses the persisted row and the same delivery key.
    await h.Handler.ProcessOnceAsync(CancellationToken.None);
    Assert.Equal(2, h.Retain.Calls.Count);
    Assert.Equal(first.DeliveryKey, h.Retain.Calls[1].DeliveryKey);
    Assert.Equal(first.EventId, h.Retain.Calls[1].EventId);
    Assert.Equal(1, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_action WHERE status = 'done' AND attempts = 2;"));

    // A second trigger inside the cooldown does not create a second action.
    h.Clock.UtcNow = Start.AddSeconds(3);
    await h.Store.AcceptFactAsync(
      Fact("fact-2", 2, contact: SensorContacts.Open), Source, CancellationToken.None);
    await h.Handler.ProcessOnceAsync(CancellationToken.None);
    Assert.Equal(1, await h.Db.CountAsync("SELECT count(*) FROM reaction_action;"));

    // After the cooldown a new trigger creates its own row and call.
    h.Clock.UtcNow = Start.AddSeconds(20);
    await h.Store.AcceptFactAsync(
      Fact("fact-3", 3, contact: SensorContacts.Closed), Source, CancellationToken.None);
    await h.Handler.ProcessOnceAsync(CancellationToken.None);
    Assert.Equal(2, await h.Db.CountAsync("SELECT count(*) FROM reaction_action;"));
    Assert.Equal(3, h.Retain.Calls.Count);
  }

  [Fact]
  public async Task LocalPanelSubscriptionRetainsOnItsOwnCamera()
  {
    var panelPart = new LocalMapPart(ZoneObjectId, "fire_panel", PanelId, "zone", ZoneToken);
    var reaction = new LocalReaction
    {
      SubscriptionId = SubscriptionId,
      Name = "panel-retain",
      Version = RuleVersion,
      EventName = LocalReactionEvents.DeviceState,
      ArmedCondition = "any",
      CooldownMs = 0,
      Selector = new LocalReactionSelector
      {
        ObjectIds = [ZoneObjectId],
        Props = new Dictionary<string, string> { ["state"] = FirePanelStates.FireAlarm },
      },
      Actions =
      [
        new LocalReactionAction
        {
          Position = 0,
          Kind = "retain_recording",
          Parameters = JsonDocument.Parse(JsonSerializer.Serialize(new
          {
            cameras = new[] { CameraId },
            timeout_seconds = TimeoutSeconds,
            raise_alarm = true,
          })).RootElement.Clone(),
        },
      ],
      Scope = LocalReactionScopes.Local,
    };
    var context = new LocalRuleContext(
      [reaction],
      new Dictionary<string, LocalMapPart> { [panelPart.IdentityKey] = panelPart },
      new Dictionary<string, LocalMapPart> { [panelPart.ObjectId] = panelPart });
    var h = await CreateHarnessAsync(context);
    if (h is null)
      return;

    await h.Store.AcceptFactAsync(
      Fact("fire-1", 1, state: FirePanelStates.FireAlarm,
        sourceKind: "fire_panel", sourceId: PanelId, partKind: "zone", partToken: ZoneToken),
      Source, CancellationToken.None);
    await h.Handler.ProcessOnceAsync(CancellationToken.None);

    var call = Assert.Single(h.Retain.Calls);
    Assert.Equal(CameraId, call.CameraId);
    Assert.True(call.RaiseAlarm);
    Assert.Equal("1", await h.Db.ScalarAsync(
      "SELECT count(*)::text FROM reaction_history WHERE kind = 'reaction.action' AND scope = 'local';"));
  }

  [Fact]
  public async Task LocalAlarmAndActionStayDurableWithoutAnActiveSiteSession()
  {
    var h = await CreateHarnessAsync(SensorContext(SensorReaction()), connected: false);
    if (h is null)
      return;

    await h.Store.AcceptFactAsync(
      Fact("fact-1", 1, contact: SensorContacts.Closed), null, CancellationToken.None);
    await h.Handler.ProcessOnceAsync(CancellationToken.None);

    // Without a connected Site the alarm, history and local action are still recorded and the
    // retained clip call still goes to the assigned camera; only the outbox rows stay unassigned.
    Assert.Equal(1, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_alarm WHERE active = true AND alarm_kind = 'sensor';"));
    Assert.Equal(1, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_history WHERE kind = 'alarm.started';"));
    Assert.Equal(1, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_history WHERE kind = 'reaction.action' AND scope = 'local';"));
    var call = Assert.Single(h.Retain.Calls);
    Assert.Equal(CameraId, call.CameraId);
    Assert.Equal((uint)TimeoutSeconds, call.TimeoutSeconds);
    Assert.Equal(Start.AddSeconds(1), call.AlarmStartTs.ToDateTime());
    Assert.Equal(0, await h.Db.CountAsync(
      "SELECT count(*) FROM outbound_change WHERE producer = 'vmsreactions';"));
    Assert.True(await h.Db.CountAsync(
      "SELECT count(*) FROM outbound_unassigned WHERE producer = 'vmsreactions';") >= 3);
  }

  [Fact]
  public async Task ARedeliveredFactAfterReconnectRunsOneEpisodeAndOneAction()
  {
    var h = await CreateHarnessAsync(SensorContext(SensorReaction()));
    if (h is null)
      return;

    await h.Store.AcceptFactAsync(
      Fact("fact-1", 1, contact: SensorContacts.Closed), Source, CancellationToken.None);
    await h.Handler.ProcessOnceAsync(CancellationToken.None);
    Assert.Single(h.Retain.Calls);
    Assert.Equal(1, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_alarm WHERE active = true;"));
    Assert.Equal(1, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_history WHERE kind = 'alarm.started';"));
    Assert.Equal(1, await h.Db.CountAsync("SELECT count(*) FROM reaction_action;"));

    // The source lost the acknowledgement and retries the same delivery key after a restart:
    // the journal keeps the fact once and neither a second episode nor a second action runs.
    var restarted = new ReactionsStore(h.Db.Source, h.Clock);
    var duplicate = await restarted.AcceptFactAsync(
      Fact("fact-1", 1, contact: SensorContacts.Closed), Source, CancellationToken.None);
    Assert.True(duplicate.Duplicate);
    var restartedHandler = new LocalRuleHandler(
      new LocalRuleStore(h.Db.Source, h.Clock), h.Arming, h.Context, h.Retain,
      new FakeSourceContext(), NullLogger<LocalRuleHandler>.Instance, h.Clock);
    await restartedHandler.ProcessOnceAsync(CancellationToken.None);

    Assert.Single(h.Retain.Calls);
    Assert.Equal(1, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_alarm WHERE active = true;"));
    Assert.Equal(1, await h.Db.CountAsync(
      "SELECT count(*) FROM reaction_history WHERE kind = 'alarm.started';"));
    Assert.Equal(1, await h.Db.CountAsync("SELECT count(*) FROM reaction_action;"));
  }
}
