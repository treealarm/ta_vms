using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using VmsIntegration.Manifest;

namespace VmsCfg;

// The manifest's identity rule decides who names a device. `caller` brings a UUID, `server` lets
// VmsCfg mint one, and `uuid5` derives it from declared fields so two adapters that see the same
// panel agree on its id. The derivation is part of the contract: the namespace, the field order
// and the decimal spelling of integers are fixed here.
public static class DeviceIdentity
{
  // Fixed namespace of the device-integration identity rule. Changing it is a migration of every
  // uuid5 device id, not a local edit.
  private static readonly Guid Namespace =
    Guid.Parse("0f6f7d0e-5b7a-4c1e-9b0e-6a3f7c2d1a44");

  public static bool TryResolve(
    ManifestIdentity identity,
    string? requestedId,
    JsonObject config,
    out string id,
    out string error,
    string? restoreId = null)
  {
    id = string.Empty;
    error = string.Empty;

    switch (identity.Rule)
    {
      case "caller":
        if (!string.IsNullOrEmpty(restoreId))
        {
          error = "the caller identity brings its id; restore_device_id is not allowed";
          return false;
        }

        if (!Guid.TryParse(requestedId, out _))
        {
          error = "the caller identity requires a client UUID in 'id'";
          return false;
        }

        id = requestedId!;
        return true;

      case "server":
        if (!string.IsNullOrEmpty(requestedId))
        {
          error = "the server identity mints the id; 'id' must be empty";
          return false;
        }

        if (!string.IsNullOrEmpty(restoreId))
        {
          if (!Guid.TryParse(restoreId, out var restored))
          {
            error = "restore_device_id must be a UUID";
            return false;
          }

          // The stored form is canonical: the map node id is derived from this string, so a
          // differently spelled GUID would miss the history it is meant to restore.
          id = restored.ToString();
          return true;
        }

        id = Guid.NewGuid().ToString();
        return true;

      case "uuid5":
        if (!string.IsNullOrEmpty(requestedId))
        {
          error = "the uuid5 identity derives the id; 'id' must be empty";
          return false;
        }

        if (!TryBuildName(identity, config, out var name, out error))
          return false;

        var derived = Uuid5(Namespace, name);
        if (!string.IsNullOrEmpty(restoreId))
        {
          if (!Guid.TryParse(restoreId, out var restored) || restored != derived)
          {
            error =
              $"restore_device_id '{restoreId}' does not match the derived id '{derived}'";
            return false;
          }
        }

        id = derived.ToString();
        return true;

      default:
        error = $"unknown identity rule '{identity.Rule}'";
        return false;
    }
  }

  private static bool TryBuildName(
    ManifestIdentity identity,
    JsonObject config,
    out string name,
    out string error)
  {
    name = string.Empty;
    error = string.Empty;

    if (string.IsNullOrWhiteSpace(identity.Namespace) || identity.Fields.Count == 0)
    {
      error = "the uuid5 identity needs a namespace and at least one field";
      return false;
    }

    var parts = new List<string>(identity.Fields.Count + 1) { identity.Namespace! };
    foreach (var field in identity.Fields)
    {
      if (!config.TryGetPropertyValue(field, out var value) || value is null)
      {
        error = $"identity field '{field}' has no value";
        return false;
      }

      var text = value switch
      {
        JsonValue json when json.TryGetValue<string>(out var s) => s.Trim(),
        JsonValue json when json.TryGetValue<long>(out var i) =>
          i.ToString(CultureInfo.InvariantCulture),
        JsonValue json when json.TryGetValue<bool>(out var b) => b ? "true" : "false",
        _ => null,
      };

      if (string.IsNullOrEmpty(text))
      {
        error = $"identity field '{field}' must not be empty";
        return false;
      }

      parts.Add(text);
    }

    name = string.Join('|', parts);
    return true;
  }

  // RFC 4122 UUIDv5: SHA-1 over the namespace bytes followed by the UTF-8 name, with the version
  // and variant bits set. Written out rather than taken from a package: this id is a contract.
  private static Guid Uuid5(Guid ns, string name)
  {
    Span<byte> namespaceBytes = stackalloc byte[16];
    ns.TryWriteBytes(namespaceBytes, bigEndian: true, out _);

    var nameBytes = Encoding.UTF8.GetBytes(name);
    var input = new byte[namespaceBytes.Length + nameBytes.Length];
    namespaceBytes.CopyTo(input);
    nameBytes.CopyTo(input, namespaceBytes.Length);

    Span<byte> hash = stackalloc byte[20];
    SHA1.HashData(input, hash);

    hash[6] = (byte)((hash[6] & 0x0F) | 0x50);
    hash[8] = (byte)((hash[8] & 0x3F) | 0x80);

    Span<byte> guidBytes = stackalloc byte[16];
    hash[..16].CopyTo(guidBytes);
    return new Guid(guidBytes, bigEndian: true);
  }
}
