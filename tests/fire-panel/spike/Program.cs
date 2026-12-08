using System.IO.BACnet;

// Test-only BACnet helper for the fire-panel bench. It proves routed reads and
// sends LifeSafetyOperation reset because the simulator has no HTTP reset route.
// The adapter never resets: the panel is the source of truth.

const string host = "127.0.0.1";
const int port = 47808;
const uint deviceInstance = 1002;
const ushort dnet = 100;
byte[] dadr = { 0x01 };

var transport = new BacnetIpUdpProtocolTransport(0xBAC1, localEndpointIp: "127.0.0.1");
var client = new BacnetClient(transport) { Timeout = 3000, Retries = 1 };
client.Start();

var panel = new BacnetAddress(BacnetAddressTypes.IP, host, port)
{
    RoutedSource = new BacnetAddress(BacnetAddressTypes.None, dnet, dadr),
};

var mode = args.Length == 0 ? "read" : args[0];
switch (mode)
{
    case "read":
    {
        var device = new BacnetObjectId(BacnetObjectTypes.OBJECT_DEVICE, deviceInstance);
        var objectList = await client.ReadPropertyAsync(panel, device, BacnetPropertyIds.PROP_OBJECT_LIST);
        foreach (var entry in objectList)
        {
            if (entry.Value is not BacnetObjectId id || id.Type != BacnetObjectTypes.OBJECT_LIFE_SAFETY_ZONE)
                continue;

            var name = await client.ReadPropertyAsync(panel, id, BacnetPropertyIds.PROP_OBJECT_NAME);
            var value = await client.ReadPropertyAsync(panel, id, BacnetPropertyIds.PROP_PRESENT_VALUE);
            Console.WriteLine($"{id.Instance}\t{name[0].Value}\t{value[0].Value}");
        }
        break;
    }
    case "reset":
        foreach (var spec in args.Skip(1))
        {
            var id = ParseObject(spec);
            await client.LifeSafetyOperationAsync(
                panel, id, "fire-panel-bench", BacnetLifeSafetyOperations.LIFE_SAFETY_OP_RESET, 0);
            Console.WriteLine($"reset {spec}");
        }
        break;
    default:
        Console.Error.WriteLine("usage: FirePanelSpike [read | reset <type>:<instance> ...]");
        return 2;
}

return 0;

static BacnetObjectId ParseObject(string spec)
{
    var parts = spec.Split(':', 2);
    var type = parts[0] switch
    {
        "lsp" or "life-safety-point" => BacnetObjectTypes.OBJECT_LIFE_SAFETY_POINT,
        "lsz" or "life-safety-zone" => BacnetObjectTypes.OBJECT_LIFE_SAFETY_ZONE,
        _ => throw new ArgumentException($"unknown object type '{parts[0]}'"),
    };
    return new BacnetObjectId(type, uint.Parse(parts[1]));
}
