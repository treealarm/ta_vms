using Analytics;
using Google.Protobuf.WellKnownTypes;
using Microsoft.EntityFrameworkCore;

namespace VmsAnalyticsSingleton.Tests;

[Collection("analytics-postgres")]
public sealed class EmbeddingWritePostgresTests
{
  private const string CameraA = "aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa";
  private const string CameraB = "bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb";
  private const string PersonKind = "person";
  private const string Model = "reid";
  private static readonly DateTime At = new(2026, 12, 23, 12, 0, 0, DateTimeKind.Utc);

  [PostgresFact]
  public async Task ConsumerPersistFillsDenormalizedColumnsAndRegistersSpaceOnce()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var spaces = new EmbeddingSpaceRegistry();
    var signals = 0;
    spaces.SpaceRegistered += () => Interlocked.Increment(ref signals);
    var writer = new DetectionEmbeddingWriter(fixture.Factory, spaces);

    var evt = DetectionEventAt(At, CameraA, [1f, 0f]);
    var uid = await DetectionStreamConsumer.PersistAsync(
      fixture.Factory, writer, CameraA, evt, At, "event-1", null, "obj-1",
      storageId: null, cropPath: null, storeEmbeddings: true, ct: default);

    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      var detection = await db.Detections.SingleAsync(d => d.Uid == uid);
      var embedding = await db.DetectionEmbeddings.SingleAsync(e => e.DetectionId == detection.Id);
      Assert.Equal(CameraA, embedding.CameraId);
      Assert.Equal(At, embedding.DetectedAt);
      Assert.Equal(PersonKind, embedding.Kind);
      Assert.Equal(Model, embedding.Model);
    }
    Assert.True(spaces.IsRegistered(PersonKind, Model, 2));
    Assert.Equal(1, await SpaceCountAsync(fixture));
    Assert.Equal(1, signals);

    var second = DetectionEventAt(At.AddSeconds(5), CameraA, [0.6f, 0.8f]);
    await DetectionStreamConsumer.PersistAsync(
      fixture.Factory, writer, CameraA, second, At.AddSeconds(5), "event-1", null, "obj-1",
      storageId: null, cropPath: null, storeEmbeddings: true, ct: default);

    Assert.Equal(1, await SpaceCountAsync(fixture));
    Assert.Equal(1, signals);
  }

  [PostgresFact]
  public async Task RolledBackEmbeddingWriteRetriesSpaceRegistrationOnNextWrite()
  {
    await using var fixture = await AnalyticsPostgres.OpenAsync();
    if (fixture is null) return;
    var existingUid = await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraA, 7, PersonKind, At, [1f, 0f], Model);
    var spaces = new EmbeddingSpaceRegistry();
    var signals = 0;
    spaces.SpaceRegistered += () => Interlocked.Increment(ref signals);
    var writer = new DetectionEmbeddingWriter(fixture.Factory, spaces);

    DbDetection existing;
    await using (var db = await fixture.Factory.CreateDbContextAsync())
      existing = await db.Detections.SingleAsync(d => d.Uid == existingUid);

    // A duplicate embedding id makes the insert fail after the space row was written in the same
    // transaction; the rollback leaves no space row and no in-memory registration behind.
    await Assert.ThrowsAsync<DbUpdateException>(() =>
      writer.WriteAsync(existing, [1f, 0f], Model, default));
    Assert.Equal(0, await SpaceCountAsync(fixture));
    Assert.False(spaces.IsRegistered(PersonKind, Model, 2));
    Assert.Equal(0, signals);

    var retryUid = await AnalyticsPostgres.InsertDetectionAsync(
      fixture.Factory, CameraB, 8, PersonKind, At.AddSeconds(1), null, Model);
    DbDetection retry;
    await using (var db = await fixture.Factory.CreateDbContextAsync())
      retry = await db.Detections.SingleAsync(d => d.Uid == retryUid);

    await writer.WriteAsync(retry, [0.6f, 0.8f], Model, default);

    Assert.Equal(1, await SpaceCountAsync(fixture));
    Assert.True(spaces.IsRegistered(PersonKind, Model, 2));
    Assert.Equal(1, signals);
    await using (var db = await fixture.Factory.CreateDbContextAsync())
    {
      var embedding = await db.DetectionEmbeddings.SingleAsync(e => e.DetectionId == retry.Id);
      Assert.Equal(CameraB, embedding.CameraId);
      Assert.Equal(At.AddSeconds(1), embedding.DetectedAt);
    }
  }

  private static DetectionEvent DetectionEventAt(DateTime at, string cameraId, float[] vector)
  {
    var evt = new DetectionEvent
    {
      WatchId = cameraId,
      TrackId = 7,
      Kind = Analytics.DetectionKind.Person,
      Confidence = 0.9f,
      DetectedAt = Timestamp.FromDateTime(at),
      EmbeddingModel = Model,
    };
    evt.Embedding.AddRange(vector);
    return evt;
  }

  private static async Task<int> SpaceCountAsync(AnalyticsPostgres.Fixture fixture)
  {
    await using var db = await fixture.Factory.CreateDbContextAsync();
    return await db.Database
      .SqlQueryRaw<int>("SELECT count(*)::int AS \"Value\" FROM embedding_spaces")
      .SingleAsync();
  }
}
