using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Vms.Cfg;
using VmsIntegration.Manifest;

namespace VmsCfg;

// Every kind that is not core-owned: identity and lifecycle in the registry, values in
// device_config, validated against the field descriptors of its manifest. There is no table per
// kind and no kind-specific code here; the adapter owns the meaning of the fields.
public sealed class ManifestDeviceLifecycleHandler(DeviceRegistryStorage storage)
  : IDeviceLifecycleHandler
{
  public bool Handles(DeviceKindDescriptor descriptor) =>
    string.Equals(descriptor.ConfigStorage, "generic", StringComparison.Ordinal);

  public async Task<DeviceWriteResult> CreateAsync(
    VmsCfgDbContext db,
    DeviceDraft draft,
    DeviceKindDescriptor descriptor,
    CancellationToken ct)
  {
    var row = new DbDevice
    {
      Id = draft.Id,
      Kind = draft.Kind,
      Integration = draft.Integration,
      Name = draft.Name,
      Enabled = draft.Enabled,
      Generation = Guid.NewGuid(),
      ConfigRevision = 1,
      CreatedAt = DateTime.UtcNow,
      InstanceAppId = draft.InstanceAppId,
    };
    db.Devices.Add(row);
    db.DeviceConfigs.Add(new DbDeviceConfig
    {
      DeviceId = draft.Id,
      SchemaVersion = (int)descriptor.ConfigSchemaVersion,
      Config = JsonCanonicalizer.Canonicalize(draft.NormalizedConfig),
    });
    await db.SaveChangesAsync(ct);

    return new DeviceWriteResult(
      Build(row, draft.NormalizedConfig), AfterCommit: null);
  }

  public async Task<DeviceWriteResult> UpdateAsync(
    VmsCfgDbContext db,
    DeviceDraft draft,
    DeviceKindDescriptor descriptor,
    CancellationToken ct)
  {
    var row = await db.Devices.FirstAsync(d => d.Id == draft.Id, ct);
    var revision = false;

    if (!string.Equals(row.Name, draft.Name, StringComparison.Ordinal))
    {
      row.Name = draft.Name;
      revision = true;
    }

    if (row.Enabled != draft.Enabled)
    {
      row.Enabled = draft.Enabled;
      revision = true;
    }

    row.InstanceAppId = draft.InstanceAppId;

    var config = await db.DeviceConfigs.FirstOrDefaultAsync(c => c.DeviceId == draft.Id, ct);
    JsonObject responseConfig;

    if (draft.HasConfig)
    {
      var canonical = JsonCanonicalizer.Canonicalize(draft.NormalizedConfig);
      var schemaVersion = (int)descriptor.ConfigSchemaVersion;
      var storedCanonical = config is null
        ? string.Empty
        : JsonCanonicalizer.Canonicalize(JsonNode.Parse(config.Config));

      if (config is null)
      {
        config = new DbDeviceConfig
        {
          DeviceId = draft.Id,
          SchemaVersion = schemaVersion,
          Config = canonical,
        };
        db.DeviceConfigs.Add(config);
        revision = true;
      }
      else if (!string.Equals(storedCanonical, canonical, StringComparison.Ordinal)
               || config.SchemaVersion != schemaVersion)
      {
        config.Config = canonical;
        config.SchemaVersion = schemaVersion;
        revision = true;
      }

      responseConfig = draft.NormalizedConfig;
    }
    else
    {
      responseConfig = config is null
        ? new JsonObject()
        : JsonNode.Parse(config.Config) as JsonObject ?? new JsonObject();
    }

    if (revision)
      row.ConfigRevision++;

    await db.SaveChangesAsync(ct);
    return new DeviceWriteResult(Build(row, responseConfig), AfterCommit: null);
  }

  public async Task<Device> LoadAsync(
    DbDevice row,
    DeviceKindDescriptor descriptor,
    string containerId,
    CancellationToken ct)
  {
    var json = await storage.GetConfigAsync(row.Id, ct);
    var config = json is null
      ? new JsonObject()
      : JsonNode.Parse(json) as JsonObject ?? new JsonObject();
    return Build(row, config);
  }

  public async Task<DeviceWriteResult> SetEnabledAsync(
    VmsCfgDbContext db,
    DbDevice row,
    bool enabled,
    CancellationToken ct)
  {
    if (row.Enabled != enabled)
    {
      row.Enabled = enabled;
      row.ConfigRevision++;
      await db.SaveChangesAsync(ct);
    }

    return new DeviceWriteResult(
      new Device { Summary = DeviceLifecycleService.ToSummary(row, string.Empty) },
      AfterCommit: null);
  }

  public async Task<DeviceWriteResult> DeleteAsync(
    VmsCfgDbContext db,
    DbDevice row,
    CancellationToken ct)
  {
    var device = new Device { Summary = DeviceLifecycleService.ToSummary(row, string.Empty) };
    db.Devices.Remove(row);
    await db.SaveChangesAsync(ct);
    return new DeviceWriteResult(device, AfterCommit: null);
  }

  private static Device Build(DbDevice row, JsonObject config) => new()
  {
    Summary = DeviceLifecycleService.ToSummary(row, string.Empty),
    Generic = new GenericConfig { Fields = ProtoJson.ToStruct(config) },
  };
}
