using System.IO.BACnet;

namespace VmsBacnet.Bacnet;

/// <summary>
/// The one operation this service needs from the BACnet stack. It exists so a sweep can be driven
/// from a test without a UDP socket; the production implementation wraps the started stack.
/// </summary>
internal interface IBacnetPropertyReader
{
  Task<IList<BacnetValue>> ReadAsync(
    BacnetAddress address,
    BacnetObjectId objectId,
    BacnetPropertyIds propertyId,
    CancellationToken ct);
}

/// <summary>One started BACnet/IP stack for the process, reading properties by routed address.</summary>
internal sealed class BacnetStackReader : IBacnetPropertyReader
{
  // The stack's own UDP port. It must not be 47808: that is the simulator's published port on the
  // same host during the bench.
  private const int LocalPort = 0xBAC1;

  private readonly BacnetClient _client;

  public BacnetStackReader(string? localEndpointIp)
  {
    // A host with several interfaces cannot let the stack guess; BACNET_LOCAL_IP names the one.
    // A container with a single interface leaves it unset and the stack picks it.
    var transport = new BacnetIpUdpProtocolTransport(
      LocalPort, localEndpointIp: localEndpointIp);
    _client = new BacnetClient(transport) { Timeout = 5000, Retries = 1 };
    _client.Start();
  }

  public Task<IList<BacnetValue>> ReadAsync(
    BacnetAddress address,
    BacnetObjectId objectId,
    BacnetPropertyIds propertyId,
    CancellationToken ct) =>
    _client.ReadPropertyAsync(address, objectId, propertyId, 0, uint.MaxValue, ct);
}
