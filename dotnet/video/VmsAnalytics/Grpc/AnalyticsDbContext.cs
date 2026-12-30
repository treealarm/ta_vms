using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Pgvector;

namespace VmsAnalytics;

public sealed class AnalyticsDbContext(DbContextOptions<AnalyticsDbContext> options) : DbContext(options)
{
  // Camera and storage ids are UUID columns; the gRPC contract and this service's own code carry
  // them as strings (a UUID formatted as text). The conversion lives here, at the one boundary
  // where the database type matters.
  private static readonly ValueConverter<string, Guid> UuidText =
    new(id => Guid.Parse(id), id => id.ToString());

  private static readonly ValueConverter<string?, Guid?> NullableUuidText =
    new(id => string.IsNullOrEmpty(id) ? null : Guid.Parse(id),
        id => id == null ? null : id.Value.ToString());

  public DbSet<DbDetection> Detections { get; set; }
  public DbSet<DbDetectionEmbedding> DetectionEmbeddings { get; set; }
  public DbSet<DbObjectSession> ObjectSessions { get; set; }
  public DbSet<DbDetectionDelivery> DetectionDeliveries { get; set; }
  public DbSet<DbDeviceHistoryTombstone> DeviceHistoryTombstones { get; set; }

  protected override void OnModelCreating(ModelBuilder modelBuilder)
  {
    modelBuilder.Entity<DbDetection>(e =>
    {
      e.ToTable("detections");
      e.HasKey(x => x.Id);
      e.Property(x => x.Id).HasColumnName("id");
      e.Property(x => x.Uid).HasColumnName("uid");
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.ServerId).HasColumnName("server_id");
      e.Property(x => x.TrackId).HasColumnName("track_id");
      e.Property(x => x.Kind).HasColumnName("kind");
      e.Property(x => x.Confidence).HasColumnName("confidence");
      e.Property(x => x.DetectedAt).HasColumnName("detected_at");
      e.Property(x => x.EventId).HasColumnName("event_id");
      e.Property(x => x.EventUuid).HasColumnName("event_uuid");
      e.Property(x => x.ObjectId).HasColumnName("object_id");
      e.Property(x => x.StorageId).HasColumnName("storage_id").HasConversion(NullableUuidText);
      e.Property(x => x.CropPath).HasColumnName("crop_path");
      e.Property(x => x.PlateText).HasColumnName("plate_text");
      e.Property(x => x.MapEventAt).HasColumnName("map_event_at");
      e.HasIndex(x => x.Uid).IsUnique();
      e.HasIndex(x => new { x.CameraId, x.DetectedAt });
      e.HasIndex(x => x.EventId);
      e.HasIndex(x => x.EventUuid);
      e.HasIndex(x => x.ObjectId);
    });

    modelBuilder.Entity<DbDetectionEmbedding>(e =>
    {
      e.ToTable("detection_embeddings");
      e.HasKey(x => x.DetectionId);
      e.Property(x => x.DetectionId).HasColumnName("detection_id");
      e.Property(x => x.Kind).HasColumnName("kind");
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.DetectedAt).HasColumnName("detected_at");
      e.Property(x => x.Dim).HasColumnName("dim");
      e.Property(x => x.Embedding).HasColumnName("embedding");
      if (Database.ProviderName == "Microsoft.EntityFrameworkCore.InMemory")
      {
        // The in-memory provider has no pgvector mapping; keep the same normalized values as
        // text so the unit-test contexts can store and read them.
        var converter = new ValueConverter<Vector, string>(
          v => string.Join(',', v.ToArray().Select(x => x.ToString("R", System.Globalization.CultureInfo.InvariantCulture))),
          s => new Vector(s.Length == 0
            ? Array.Empty<float>()
            : s.Split(',').Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray()));
        var comparer = new ValueComparer<Vector>(
          (a, b) => a != null && b != null && a.ToArray().SequenceEqual(b.ToArray()),
          v => v.ToArray().Aggregate(0, (hash, x) => HashCode.Combine(hash, x.GetHashCode())),
          v => v);
        e.Property(x => x.Embedding).HasConversion(converter, comparer);
      }
      e.Property(x => x.Model).HasColumnName("model");
      e.HasIndex(x => new { x.Kind, x.Model, x.Dim });
    });

    modelBuilder.Entity<DbObjectSession>(e =>
    {
      e.ToTable("object_sessions");
      e.HasKey(x => x.ObjectId);
      e.Property(x => x.ObjectId).HasColumnName("object_id");
      e.Property(x => x.EventId).HasColumnName("event_id");
      e.Property(x => x.StartedAt).HasColumnName("started_at");
      e.Property(x => x.LastSeen).HasColumnName("last_seen");
      e.HasIndex(x => x.LastSeen);
    });

    modelBuilder.Entity<DbDeviceHistoryTombstone>(e =>
    {
      e.ToTable("device_history_tombstone");
      e.HasKey(x => x.CameraId);
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.PurgedAt).HasColumnName("purged_at");
    });

    modelBuilder.Entity<DbDetectionDelivery>(e =>
    {
      e.ToTable("detection_deliveries");
      e.HasKey(x => new { x.CameraId, x.TrackId, x.Kind, x.DetectedAt });
      e.Property(x => x.CameraId).HasColumnName("camera_id").HasConversion(UuidText);
      e.Property(x => x.ServerId).HasColumnName("server_id");
      e.Property(x => x.TrackId).HasColumnName("track_id");
      e.Property(x => x.Kind).HasColumnName("kind");
      e.Property(x => x.DetectedAt).HasColumnName("detected_at");
      e.Property(x => x.ObjectId).HasColumnName("object_id");
      e.Property(x => x.EventId).HasColumnName("event_id");
      e.Property(x => x.CropState).HasColumnName("crop_state");
      e.Property(x => x.StorageId).HasColumnName("storage_id").HasConversion(NullableUuidText);
      e.Property(x => x.CropPath).HasColumnName("crop_path");
      e.Property(x => x.RetainState).HasColumnName("retain_state");
      e.Property(x => x.EventUuid).HasColumnName("event_uuid");
      e.Property(x => x.DetectionId).HasColumnName("detection_id");
      e.HasIndex(x => x.DetectionId).IsUnique();
      e.HasOne(x => x.Detection)
        .WithMany()
        .HasForeignKey(x => x.DetectionId)
        .OnDelete(DeleteBehavior.Cascade);
    });
  }
}

public sealed class DbDeviceHistoryTombstone
{
  public string CameraId { get; set; } = string.Empty;
  public DateTime PurgedAt { get; set; }
}

public sealed class DbObjectSession
{
  public string ObjectId { get; set; } = string.Empty;
  public string EventId { get; set; } = string.Empty;
  public DateTime StartedAt { get; set; }
  public DateTime LastSeen { get; set; }
}

public sealed class DbDetectionDelivery
{
  public string CameraId { get; set; } = string.Empty;
  /// <summary>The node that created this delivery (immutable after initialization).</summary>
  public string ServerId { get; set; } = string.Empty;
  public long TrackId { get; set; }
  public string Kind { get; set; } = string.Empty;
  public DateTime DetectedAt { get; set; }
  public string? ObjectId { get; set; }
  public string? EventId { get; set; }
  public string CropState { get; set; } = DeliveryStates.Pending;
  public string? StorageId { get; set; }
  public string? CropPath { get; set; }
  public string RetainState { get; set; } = DeliveryStates.Pending;
  public Guid? EventUuid { get; set; }
  public long? DetectionId { get; set; }
  public DbDetection? Detection { get; set; }
}

public sealed class DbDetection
{
  public long Id { get; set; }
  /// <summary>External, node-independent detection id (uuid).</summary>
  public Guid Uid { get; set; } = Guid.NewGuid();
  public string CameraId { get; set; } = string.Empty;
  /// <summary>The node that wrote the row (and owns its crop file on local disk).</summary>
  public string ServerId { get; set; } = string.Empty;
  public long TrackId { get; set; }
  public string Kind { get; set; } = string.Empty;
  public float Confidence { get; set; }
  public DateTime DetectedAt { get; set; }
  /// <summary>retention_events.event_id (ta_fs) — the group this detection's episode belongs to.</summary>
  public string? EventId { get; set; }
  /// <summary>retention_events.event_uuid (ta_fs) — the specific episode this detection triggered;
  /// the gallery link. Returned by RetainEvent (VmsFs owns episode identity).</summary>
  public Guid? EventUuid { get; set; }
  /// <summary>Re-identification label of the physical object (cross-camera); null when not resolved.</summary>
  public string? ObjectId { get; set; }
  /// <summary>Storage volume the crop was written to; null = no crop saved.</summary>
  public string? StorageId { get; set; }
  /// <summary>Path relative to the storage root, like clips' file_path.</summary>
  public string? CropPath { get; set; }
  public string? PlateText { get; set; }
  /// <summary>When the detection was handed to VmsMap as `analytics-event`; null = not yet (or
  /// given up on). The publisher's sweep reads only the nulls, so a crash between the insert and
  /// the publish loses nothing.</summary>
  public DateTime? MapEventAt { get; set; }
}

public sealed class DbDetectionEmbedding
{
  public long DetectionId { get; set; }
  public string Kind { get; set; } = string.Empty;
  /// <summary>Immutable copy of the detection's camera and time, kept on the embedding table so
  /// the HNSW scan sees time/camera filters itself (iterative scan underfills behind a join).</summary>
  public string CameraId { get; set; } = string.Empty;
  public DateTime DetectedAt { get; set; }
  public int Dim { get; set; }
  public Vector Embedding { get; set; } = new(Array.Empty<float>());
  /// <summary>The model that produced the vector (analytics.proto embedding_model); empty for rows
  /// written before the worker named it. Vectors are comparable only within one model.</summary>
  public string Model { get; set; } = string.Empty;
}
