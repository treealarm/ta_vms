using System.Security.Cryptography;
using System.Text;

namespace VmsBacnet;

/// <summary>
/// The deterministic map id of a panel. UUIDv5 over a stable logical network key and the BACnet
/// device instance; the routing network number is deliberately absent, because re-routing a panel
/// must not make it a new device.
/// </summary>
public static class BacnetIdentity
{
  // A fixed namespace for ta_vms identifiers. Changing it changes every panel's id and is a
  // migration, not a refactor.
  private static readonly Guid Namespace = new("0f6f7d0e-5b7a-4c1e-9b0e-6a3f7c2d1a44");

  public static Guid For(string networkKey, uint deviceInstance) =>
    For($"{networkKey}|{deviceInstance}");

  internal static Guid For(string name)
  {
    var namespaceBytes = ToNetworkOrder(Namespace);
    var nameBytes = Encoding.UTF8.GetBytes("bacnet|" + name);
    var input = new byte[namespaceBytes.Length + nameBytes.Length];
    namespaceBytes.CopyTo(input, 0);
    nameBytes.CopyTo(input, namespaceBytes.Length);

    var hash = SHA1.HashData(input);
    hash[6] = (byte)((hash[6] & 0x0F) | 0x50); // version 5
    hash[8] = (byte)((hash[8] & 0x3F) | 0x80); // RFC 4122 variant

    var bytes = hash[..16];
    Swap(bytes, 0, 3);
    Swap(bytes, 1, 2);
    Swap(bytes, 4, 5);
    Swap(bytes, 6, 7);
    return new Guid(bytes);
  }

  private static byte[] ToNetworkOrder(Guid value)
  {
    var bytes = value.ToByteArray();
    Swap(bytes, 0, 3);
    Swap(bytes, 1, 2);
    Swap(bytes, 4, 5);
    Swap(bytes, 6, 7);
    return bytes;
  }

  private static void Swap(byte[] bytes, int a, int b) => (bytes[a], bytes[b]) = (bytes[b], bytes[a]);
}
