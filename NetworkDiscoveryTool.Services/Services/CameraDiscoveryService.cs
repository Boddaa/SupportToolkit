using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using NetworkDiscoveryTool.Core.Interfaces;
using NetworkDiscoveryTool.Core.Models;
using NetworkDiscoveryTool.Helpers;

namespace NetworkDiscoveryTool.Services.Services;

public sealed class CameraDiscoveryService : ICameraDiscoveryService
{
    private readonly ILogger<CameraDiscoveryService> _logger;

    [DllImport("iphlpapi.dll", ExactSpelling = true)]
    private static extern int SendARP(uint destIP, uint srcIP, byte[] pMacAddr, ref uint phyAddrLen);

    // Common surveillance & traffic subnets broadcast list (reaches cameras across all standard subnets)
    private static readonly string[] CrossSubnetBroadcasts =
    [
        "255.255.255.255", // Global limited broadcast (Layer-2 to all devices on VLAN)
        "192.168.1.255",   // Hikvision (192.168.1.64), Dahua (192.168.1.108), Uniview, etc.
        "192.168.0.255",   // i-PRO / Panasonic (192.168.0.10), D-Link
        "192.168.2.255",   // Secondary CCTV subnet
        "192.168.3.255",   // Toll lane overview
        "192.168.8.255",   // Local system network
        "192.168.10.255",  // Security VLAN
        "192.168.100.255", // ISP / Gateway subnet
        "172.16.0.255",    // ARH / Carmen LPR & Axis
        "172.16.1.255",    // ARH / Carmen LPR default
        "172.20.0.255",    // Industrial camera network
        "172.24.0.255",    // Toll camera network
        "10.0.0.255",      // Enterprise surveillance
        "10.1.1.255",      // Enterprise surveillance
        "192.0.0.255"      // Hikvision legacy factory default (192.0.0.64)
    ];

    public CameraDiscoveryService(ILogger<CameraDiscoveryService>? logger = null)
    {
        _logger = logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger<CameraDiscoveryService>.Instance;
    }

    public async Task<List<DiscoveredCamera>> DiscoverCamerasAsync(
        string? localInterfaceIp = null,
        IProgress<string>? statusProgress = null,
        CancellationToken ct = default)
    {
        var cameraDict = new ConcurrentDictionary<string, DiscoveredCamera>(StringComparer.OrdinalIgnoreCase);

        // 1. Identify local IPs & Subnets
        var hostIps = GetAllHostIps();
        var hostMacs = GetAllHostMacs();
        var localSubnets = GetAllLocalSubnets(localInterfaceIp);
        var targetIps = GetActiveLocalIps(localInterfaceIp);

        statusProgress?.Report($"Binding Zero-Config Cross-Subnet Radar to {targetIps.Count} local endpoint(s)...");

        // 2. Launch All Discovery Engines concurrently across all subnets
        statusProgress?.Report("Broadcasting Cross-Subnet Probes (ONVIF, Dahua, SADP, i-PRO, ARH & ARP)...");

        var tasks = new List<Task>
        {
            Task.Run(() => RunHikvisionSadpDiscoveryAsync(cameraDict, targetIps, hostIps, ct), ct),
            Task.Run(() => RunDahuaDiscoveryAsync(cameraDict, targetIps, hostIps, ct), ct),
            Task.Run(() => RunOnvifDiscoveryAsync(cameraDict, targetIps, hostIps, ct), ct),
            Task.Run(() => RunSsdpDiscoveryAsync(cameraDict, targetIps, hostIps, ct), ct),
            Task.Run(() => RunArhDiscoveryAsync(cameraDict, targetIps, hostIps, ct), ct),
            Task.Run(() => RunFastArpSweepAsync(cameraDict, hostIps, hostMacs, ct), ct),
            Task.Run(() => ScanArpCacheForCamerasAsync(cameraDict, hostIps, hostMacs, ct), ct)
        };

        try
        {
            await Task.WhenAll(tasks);
        }
        catch (OperationCanceledException)
        {
            // Cancelled
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "One or more camera discovery probes encountered an issue");
        }

        // 3. Post-Processing, MAC Resolution & Subnet Mismatch Evaluation
        statusProgress?.Report("Resolving MAC addresses, OUI brands & RTSP stream profiles...");

        var results = cameraDict.Values.ToList();

        var enrichTasks = results.Select(async cam =>
        {
            // Resolve MAC if missing
            if (string.IsNullOrWhiteSpace(cam.MACAddress) || cam.MACAddress == "00:00:00:00:00:00")
            {
                var resolvedMac = await MacResolver.ResolveAsync(cam.IPAddress);
                if (!string.IsNullOrWhiteSpace(resolvedMac))
                {
                    cam.MACAddress = resolvedMac;
                }
            }

            // OUI Brand Enrichment
            if (!string.IsNullOrWhiteSpace(cam.MACAddress))
            {
                var vendor = CameraOuiDatabase.Lookup(cam.MACAddress);
                if (vendor != null)
                {
                    if (cam.Brand == "Unknown" || cam.Brand == "Generic ONVIF")
                    {
                        cam.Brand = vendor.Brand;
                    }
                    if (string.IsNullOrWhiteSpace(cam.ExtraInfo) || cam.ExtraInfo.Contains("Device"))
                    {
                        cam.ExtraInfo = $"{vendor.CompanyName} ({vendor.Category})";
                    }
                }
            }

            // If Brand is still unknown, try text heuristic on model
            if (cam.Brand == "Unknown" || cam.Brand == "Generic ONVIF")
            {
                cam.Brand = CameraOuiDatabase.DetectBrandFromText($"{cam.Model} {cam.ExtraInfo}");
            }

            // Clean model name if generic
            if (cam.Model.EndsWith("Device") && !string.IsNullOrWhiteSpace(cam.ExtraInfo))
            {
                cam.Model = cam.ExtraInfo;
            }

            // Subnet mismatch check against ALL local machine subnets
            if (IPAddress.TryParse(cam.IPAddress, out var camIp))
            {
                bool inSubnet = localSubnets.Count == 0 || IsInAnyLocalSubnet(camIp, localSubnets);
                cam.IsSubnetMismatch = !inSubnet;
                if (!inSubnet)
                {
                    cam.Status = "Subnet Mismatch";
                    cam.SubnetMismatchDetails = $"Camera {cam.IPAddress} is in a different IP subnet than host";
                }
                else
                {
                    cam.Status = "Online";
                }
            }

            // Web & RTSP Links
            cam.WebUrl = $"http://{cam.IPAddress}:{cam.HttpPort}/";
            cam.RtspUrl = BuildRtspUrl(cam);
        });

        await Task.WhenAll(enrichTasks);

        // Filter out any PCs, Workstations, Recording Servers, or local host IPs/MACs
        results.RemoveAll(cam =>
            hostIps.Contains(cam.IPAddress) ||
            (!string.IsNullOrWhiteSpace(cam.MACAddress) && hostMacs.Contains(cam.MACAddress)) ||
            cam.Brand == "PC / Server" ||
            CameraOuiDatabase.IsPcOrServerText(cam.Model) ||
            CameraOuiDatabase.IsPcOrServerText(cam.ExtraInfo) ||
            CameraOuiDatabase.IsPcOrServerText(cam.SubnetMismatchDetails) ||
            CameraOuiDatabase.IsPcOrServerMac(cam.MACAddress));

        statusProgress?.Report($"Discovery finished. Discovered {results.Count} camera(s) across subnets.");
        return results.OrderBy(c => c.Brand).ThenBy(c => c.IPAddress).ToList();
    }

    // =========================================================================
    // HELPER: CREATE REUSABLE LISTENER & JOIN MULTICAST
    // =========================================================================
    private static UdpClient? CreateListener(int port)
    {
        try
        {
            var client = new UdpClient();
            client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            client.EnableBroadcast = true;
            client.Client.Bind(new IPEndPoint(IPAddress.Any, port));
            return client;
        }
        catch
        {
            return null;
        }
    }

    private static void JoinMulticastSafe(UdpClient client, string multicastIp, List<IPAddress> localIps)
    {
        try
        {
            var mcast = IPAddress.Parse(multicastIp);
            try { client.JoinMulticastGroup(mcast); } catch { }
            foreach (var ip in localIps)
            {
                try { client.JoinMulticastGroup(mcast, ip); } catch { }
            }
        }
        catch { }
    }

    // =========================================================================
    // ENGINE 1: HIKVISION SADP DISCOVERY (Multicast 239.255.255.250:37020 & Broadcast)
    // =========================================================================
    private async Task RunHikvisionSadpDiscoveryAsync(
        ConcurrentDictionary<string, DiscoveredCamera> dict,
        List<IPAddress> localIps,
        HashSet<string> hostIps,
        CancellationToken ct)
    {
        const int Port = 37020;
        var probeXml = $"<?xml version=\"1.0\" encoding=\"utf-8\"?><Probe><Uuid>{Guid.NewGuid()}</Uuid><Types>inquiry</Types></Probe>";
        byte[] requestBytes = Encoding.UTF8.GetBytes(probeXml);

        var listener = CreateListener(Port);
        if (listener != null)
        {
            JoinMulticastSafe(listener, "239.255.255.250", localIps);
        }

        var senders = new List<UdpClient>();
        try
        {
            // Build broadcast target endpoints
            var endpoints = new List<IPEndPoint>
            {
                new(IPAddress.Parse("239.255.255.250"), Port),
                new(IPAddress.Broadcast, Port)
            };
            foreach (var bcast in CrossSubnetBroadcasts)
            {
                if (IPAddress.TryParse(bcast, out var bIp))
                    endpoints.Add(new IPEndPoint(bIp, Port));
            }

            // Send probes from all active local interfaces
            foreach (var ip in localIps)
            {
                try
                {
                    var sender = new UdpClient();
                    sender.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    sender.EnableBroadcast = true;
                    sender.Client.Bind(new IPEndPoint(ip, 0));
                    senders.Add(sender);

                    foreach (var ep in endpoints)
                    {
                        try { await sender.SendAsync(requestBytes, requestBytes.Length, ep); } catch { }
                    }
                }
                catch { }
            }

            // Also broadcast directly from listener if available
            if (listener != null)
            {
                foreach (var ep in endpoints)
                {
                    try { await listener.SendAsync(requestBytes, requestBytes.Length, ep); } catch { }
                }
            }

            // Listen on both dedicated 37020 listener and sending sockets
            var allClients = new List<UdpClient>(senders);
            if (listener != null) allClients.Add(listener);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 3000 && !ct.IsCancellationRequested)
            {
                bool anyAvailable = false;
                foreach (var c in allClients)
                {
                    if (c.Available > 0)
                    {
                        anyAvailable = true;
                        try
                        {
                            var result = await c.ReceiveAsync(ct);
                            var xml = Encoding.UTF8.GetString(result.Buffer);
                            ParseSadpResponse(xml, result.RemoteEndPoint.Address.ToString(), hostIps, dict);
                        }
                        catch { }
                    }
                }

                if (!anyAvailable)
                {
                    await Task.Delay(40, ct);
                }
            }
        }
        finally
        {
            listener?.Dispose();
            foreach (var s in senders)
            {
                try { s.Dispose(); } catch { }
            }
        }
    }

    private static void ParseSadpResponse(string xml, string senderIp, HashSet<string> hostIps, ConcurrentDictionary<string, DiscoveredCamera> dict)
    {
        try
        {
            if (hostIps.Contains(senderIp) || xml.Contains("<Types>inquiry</Types>"))
                return;

            if (!xml.Contains("<ProbeMatch>") && !xml.Contains("<DeviceDescription>") && !xml.Contains("<IPv4Address>"))
                return;

            var doc = XDocument.Parse(xml);
            var root = doc.Root;
            if (root == null) return;

            var rawIp = root.Element("IPv4Address")?.Value?.Trim();
            var ip = IPAddress.TryParse(rawIp, out var parsedSadpIp) ? parsedSadpIp.ToString() : senderIp;
            if (!IPAddress.TryParse(ip, out _) || hostIps.Contains(ip))
                return;
            var mac = root.Element("MAC")?.Value;
            var model = root.Element("DeviceDescription")?.Value ?? root.Element("DeviceType")?.Value ?? "Hikvision Camera";
            var version = root.Element("SoftwareVersion")?.Value;
            var portStr = root.Element("HttpPort")?.Value ?? root.Element("CommandPort")?.Value;
            int port = 80;
            if (!string.IsNullOrWhiteSpace(portStr) && int.TryParse(portStr, out int p)) port = p;

            dict.AddOrUpdate(ip,
                _ => new DiscoveredCamera
                {
                    IPAddress = ip,
                    MACAddress = FormatMac(mac),
                    Brand = "Hikvision",
                    Model = model,
                    FirmwareVersion = version,
                    HttpPort = port,
                    Protocol = "Hikvision-SADP (Cross-Subnet)"
                },
                (_, existing) =>
                {
                    existing.Brand = "Hikvision";
                    existing.Model = model;
                    if (!string.IsNullOrWhiteSpace(mac)) existing.MACAddress = FormatMac(mac);
                    if (!string.IsNullOrWhiteSpace(version)) existing.FirmwareVersion = version;
                    return existing;
                });
        }
        catch { }
    }

    // =========================================================================
    // ENGINE 2: DAHUA DISCOVERY PROTOCOL (Broadcast UDP 37810 / 37811 / 38888)
    // =========================================================================
    private async Task RunDahuaDiscoveryAsync(
        ConcurrentDictionary<string, DiscoveredCamera> dict,
        List<IPAddress> localIps,
        HashSet<string> hostIps,
        CancellationToken ct)
    {
        const int DahuaPort = 37810;
        var query = "{\"id\":1,\"method\":\"client.search\",\"params\":{\"mac\":\"\"}}\r\n";
        byte[] queryBytes = Encoding.UTF8.GetBytes(query);

        var listener1 = CreateListener(DahuaPort);
        var listener2 = CreateListener(37811);
        if (listener1 != null) JoinMulticastSafe(listener1, "239.255.255.251", localIps);

        var senders = new List<UdpClient>();
        try
        {
            var endpoints = new List<IPEndPoint>
            {
                new(IPAddress.Broadcast, DahuaPort),
                new(IPAddress.Broadcast, 38888),
                new(IPAddress.Parse("239.255.255.251"), DahuaPort)
            };
            foreach (var bcast in CrossSubnetBroadcasts)
            {
                if (IPAddress.TryParse(bcast, out var bIp))
                {
                    endpoints.Add(new IPEndPoint(bIp, DahuaPort));
                    endpoints.Add(new IPEndPoint(bIp, 38888));
                }
            }

            foreach (var ip in localIps)
            {
                try
                {
                    var sender = new UdpClient();
                    sender.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    sender.EnableBroadcast = true;
                    sender.Client.Bind(new IPEndPoint(ip, 0));
                    senders.Add(sender);

                    foreach (var ep in endpoints)
                    {
                        try { await sender.SendAsync(queryBytes, queryBytes.Length, ep); } catch { }
                    }
                }
                catch { }
            }

            if (listener1 != null)
            {
                foreach (var ep in endpoints)
                {
                    try { await listener1.SendAsync(queryBytes, queryBytes.Length, ep); } catch { }
                }
            }

            var allClients = new List<UdpClient>(senders);
            if (listener1 != null) allClients.Add(listener1);
            if (listener2 != null) allClients.Add(listener2);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 3000 && !ct.IsCancellationRequested)
            {
                bool anyAvailable = false;
                foreach (var c in allClients)
                {
                    if (c.Available > 0)
                    {
                        anyAvailable = true;
                        try
                        {
                            var result = await c.ReceiveAsync(ct);
                            var json = Encoding.UTF8.GetString(result.Buffer);
                            ParseDahuaResponse(json, result.RemoteEndPoint.Address.ToString(), hostIps, dict);
                        }
                        catch { }
                    }
                }

                if (!anyAvailable)
                {
                    await Task.Delay(40, ct);
                }
            }
        }
        finally
        {
            listener1?.Dispose();
            listener2?.Dispose();
            foreach (var s in senders)
            {
                try { s.Dispose(); } catch { }
            }
        }
    }

    private static void ParseDahuaResponse(string json, string senderIp, HashSet<string> hostIps, ConcurrentDictionary<string, DiscoveredCamera> dict)
    {
        try
        {
            if (hostIps.Contains(senderIp))
                return;

            // Dahua query is {"id":1,"method":"client.search","params":{"mac":""}}
            // Actual camera responses contain "IPv4Address" with "ip" and "submask" or "mac"
            if (!json.Contains("IPv4Address"))
                return;

            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("params", out var paramsObj))
                return;

            string ip = senderIp;
            if (paramsObj.TryGetProperty("IPv4Address", out var ipv4) && ipv4.TryGetProperty("ip", out var ipVal))
            {
                var rawIp = ipVal.GetString()?.Trim();
                if (IPAddress.TryParse(rawIp, out var parsedDahuaIp))
                    ip = parsedDahuaIp.ToString();
            }

            if (!IPAddress.TryParse(ip, out _) || hostIps.Contains(ip))
                return;

            string? mac = null;
            if (paramsObj.TryGetProperty("mac", out var macVal))
                mac = macVal.GetString();

            string deviceType = "Dahua Camera";
            if (paramsObj.TryGetProperty("deviceType", out var devVal))
                deviceType = devVal.GetString() ?? "Dahua Camera";

            string? serialNo = null;
            if (paramsObj.TryGetProperty("serialNo", out var snVal))
                serialNo = snVal.GetString();

            string? version = null;
            if (paramsObj.TryGetProperty("version", out var verVal))
                version = verVal.GetString();

            int port = 80;
            if (paramsObj.TryGetProperty("port", out var portVal) && portVal.TryGetInt32(out int p))
                port = p;

            dict.AddOrUpdate(ip,
                _ => new DiscoveredCamera
                {
                    IPAddress = ip,
                    MACAddress = FormatMac(mac),
                    Brand = "Dahua",
                    Model = deviceType,
                    SerialNumber = serialNo,
                    FirmwareVersion = version,
                    HttpPort = port,
                    Protocol = "Dahua-Discovery (Cross-Subnet)",
                    ExtraInfo = $"SN: {serialNo}"
                },
                (_, existing) =>
                {
                    existing.Brand = "Dahua";
                    existing.Model = deviceType;
                    if (!string.IsNullOrWhiteSpace(mac)) existing.MACAddress = FormatMac(mac);
                    if (!string.IsNullOrWhiteSpace(serialNo)) existing.SerialNumber = serialNo;
                    if (!string.IsNullOrWhiteSpace(version)) existing.FirmwareVersion = version;
                    return existing;
                });
        }
        catch { }
    }

    // =========================================================================
    // ENGINE 3: ONVIF WS-DISCOVERY (Multicast 239.255.255.250:3702 & Broadcast)
    // =========================================================================
    private async Task RunOnvifDiscoveryAsync(
        ConcurrentDictionary<string, DiscoveredCamera> dict,
        List<IPAddress> localIps,
        HashSet<string> hostIps,
        CancellationToken ct)
    {
        const int Port = 3702;
        var messageId = Guid.NewGuid().ToString();
        var probeXml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <e:Envelope xmlns:e="http://www.w3.org/2003/05/soap-envelope"
                        xmlns:w="http://schemas.xmlsoap.org/ws/2004/08/addressing"
                        xmlns:d="http://schemas.xmlsoap.org/ws/2005/04/discovery"
                        xmlns:dn="http://www.onvif.org/ver10/network/wsdl">
              <e:Header>
                <w:MessageID>uuid:{messageId}</w:MessageID>
                <w:To e:mustUnderstand="true">urn:schemas-xmlsoap-org:ws:2005:04:discovery</w:To>
                <w:Action e:mustUnderstand="true">http://schemas.xmlsoap.org/ws/2005/04/discovery/Probe</w:Action>
              </e:Header>
              <e:Body>
                <d:Probe>
                  <d:Types>dn:NetworkVideoTransmitter</d:Types>
                </d:Probe>
              </e:Body>
            </e:Envelope>
            """;

        byte[] requestBytes = Encoding.UTF8.GetBytes(probeXml);

        var listener = CreateListener(Port);
        if (listener != null)
        {
            JoinMulticastSafe(listener, "239.255.255.250", localIps);
        }

        var senders = new List<UdpClient>();
        try
        {
            var endpoints = new List<IPEndPoint>
            {
                new(IPAddress.Parse("239.255.255.250"), Port),
                new(IPAddress.Broadcast, Port)
            };
            foreach (var bcast in CrossSubnetBroadcasts)
            {
                if (IPAddress.TryParse(bcast, out var bIp))
                    endpoints.Add(new IPEndPoint(bIp, Port));
            }

            foreach (var ip in localIps)
            {
                try
                {
                    var sender = new UdpClient();
                    sender.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    sender.EnableBroadcast = true;
                    sender.Client.Bind(new IPEndPoint(ip, 0));
                    senders.Add(sender);

                    foreach (var ep in endpoints)
                    {
                        try { await sender.SendAsync(requestBytes, requestBytes.Length, ep); } catch { }
                    }
                }
                catch { }
            }

            if (listener != null)
            {
                foreach (var ep in endpoints)
                {
                    try { await listener.SendAsync(requestBytes, requestBytes.Length, ep); } catch { }
                }
            }

            var allClients = new List<UdpClient>(senders);
            if (listener != null) allClients.Add(listener);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 3500 && !ct.IsCancellationRequested)
            {
                bool anyAvailable = false;
                foreach (var c in allClients)
                {
                    if (c.Available > 0)
                    {
                        anyAvailable = true;
                        try
                        {
                            var result = await c.ReceiveAsync(ct);
                            var response = Encoding.UTF8.GetString(result.Buffer);
                            ParseOnvifResponse(response, result.RemoteEndPoint.Address.ToString(), hostIps, dict);
                        }
                        catch { }
                    }
                }

                if (!anyAvailable)
                {
                    await Task.Delay(40, ct);
                }
            }
        }
        finally
        {
            listener?.Dispose();
            foreach (var s in senders)
            {
                try { s.Dispose(); } catch { }
            }
        }
    }

    private static void ParseOnvifResponse(string xml, string senderIp, HashSet<string> hostIps, ConcurrentDictionary<string, DiscoveredCamera> dict)
    {
        try
        {
            if (hostIps.Contains(senderIp) || xml.Contains("<d:Probe>") || xml.Contains("<d:Types>"))
                return;

            if (!xml.Contains("ProbeMatch") && !xml.Contains("Hello"))
                return;

            var doc = XDocument.Parse(xml);
            XNamespace d = "http://schemas.xmlsoap.org/ws/2005/04/discovery";

            var probeMatches = doc.Descendants(d + "ProbeMatch");
            if (!probeMatches.Any()) probeMatches = doc.Descendants(d + "Hello");

            foreach (var match in probeMatches)
            {
                var xaddrs = match.Element(d + "XAddrs")?.Value ?? string.Empty;
                var scopes = match.Element(d + "Scopes")?.Value ?? string.Empty;

                if (CameraOuiDatabase.IsPcOrServerText(scopes) || CameraOuiDatabase.IsPcOrServerText(xaddrs))
                    continue;

                var ip = senderIp;
                int port = 80;

                var urlMatch = Regex.Match(xaddrs, @"https?://(?<host>[^:/]+)(?::(?<port>\d+))?", RegexOptions.IgnoreCase);
                if (urlMatch.Success)
                {
                    var rawHost = urlMatch.Groups["host"].Value.Trim();
                    if (IPAddress.TryParse(rawHost, out var parsedOnvifIp))
                        ip = parsedOnvifIp.ToString();
                    if (int.TryParse(urlMatch.Groups["port"].Value, out int parsedPort) && parsedPort > 0 && parsedPort <= 65535)
                        port = parsedPort;
                }

                if (!IPAddress.TryParse(ip, out _) || hostIps.Contains(ip))
                    continue;

                string model = "ONVIF Camera";
                string brand = "Generic ONVIF";
                string extra = string.Empty;

                var scopeParts = scopes.Split([' ', '\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries);
                foreach (var s in scopeParts)
                {
                    if (s.Contains("hardware/", StringComparison.OrdinalIgnoreCase))
                    {
                        model = Uri.UnescapeDataString(s.Substring(s.IndexOf("hardware/", StringComparison.OrdinalIgnoreCase) + 9));
                    }
                    else if (s.Contains("name/", StringComparison.OrdinalIgnoreCase))
                    {
                        var name = Uri.UnescapeDataString(s.Substring(s.IndexOf("name/", StringComparison.OrdinalIgnoreCase) + 5));
                        if (name.Length > 2) model = name;
                    }
                    else if (s.Contains("location/", StringComparison.OrdinalIgnoreCase))
                    {
                        extra = Uri.UnescapeDataString(s.Substring(s.IndexOf("location/", StringComparison.OrdinalIgnoreCase) + 9));
                    }
                }

                brand = CameraOuiDatabase.DetectBrandFromText($"{model} {scopes}");
                if (brand == "PC / Server" || CameraOuiDatabase.IsPcOrServerText(model))
                    continue;

                dict.AddOrUpdate(ip,
                    _ => new DiscoveredCamera
                    {
                        IPAddress = ip,
                        HttpPort = port,
                        OnvifPort = port,
                        Brand = brand,
                        Model = model,
                        Protocol = "ONVIF (WS-Discovery)",
                        ExtraInfo = extra
                    },
                    (_, existing) =>
                    {
                        if (existing.Brand == "Unknown" || existing.Brand == "Generic ONVIF")
                            existing.Brand = brand;
                        if (existing.Model.Contains("Device") || existing.Model == "IP Camera")
                            existing.Model = model;
                        existing.OnvifPort = port;
                        return existing;
                    });
            }
        }
        catch { }
    }

    // =========================================================================
    // ENGINE 4: SSDP / UPNP & PANASONIC / i-PRO EASYIP
    // =========================================================================
    private async Task RunSsdpDiscoveryAsync(
        ConcurrentDictionary<string, DiscoveredCamera> dict,
        List<IPAddress> localIps,
        HashSet<string> hostIps,
        CancellationToken ct)
    {
        const int SsdpPort = 1900;
        var ssdpQuery = "M-SEARCH * HTTP/1.1\r\n" +
                        "HOST: 239.255.255.250:1900\r\n" +
                        "MAN: \"ssdp:discover\"\r\n" +
                        "MX: 2\r\n" +
                        "ST: ssdp:all\r\n\r\n";
        byte[] ssdpBytes = Encoding.UTF8.GetBytes(ssdpQuery);

        // Panasonic / i-PRO EasyIP Broadcast Discovery probe (port 10669)
        var panasonicProbe = new byte[] { 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 };

        var panasonicListener = CreateListener(10669);
        var panasonicListener2 = CreateListener(10670);

        var senders = new List<UdpClient>();
        try
        {
            var endpoints = new List<IPEndPoint>
            {
                new(IPAddress.Parse("239.255.255.250"), SsdpPort),
                new(IPAddress.Broadcast, SsdpPort),
                new(IPAddress.Broadcast, 10669),
                new(IPAddress.Broadcast, 10670)
            };
            foreach (var bcast in CrossSubnetBroadcasts)
            {
                if (IPAddress.TryParse(bcast, out var bIp))
                {
                    endpoints.Add(new IPEndPoint(bIp, SsdpPort));
                    endpoints.Add(new IPEndPoint(bIp, 10669));
                }
            }

            foreach (var ip in localIps)
            {
                try
                {
                    var sender = new UdpClient();
                    sender.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    sender.EnableBroadcast = true;
                    sender.Client.Bind(new IPEndPoint(ip, 0));
                    senders.Add(sender);

                    foreach (var ep in endpoints)
                    {
                        try
                        {
                            if (ep.Port == 10669 || ep.Port == 10670)
                                await sender.SendAsync(panasonicProbe, panasonicProbe.Length, ep);
                            else
                                await sender.SendAsync(ssdpBytes, ssdpBytes.Length, ep);
                        }
                        catch { }
                    }
                }
                catch { }
            }

            var allClients = new List<UdpClient>(senders);
            if (panasonicListener != null) allClients.Add(panasonicListener);
            if (panasonicListener2 != null) allClients.Add(panasonicListener2);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 3000 && !ct.IsCancellationRequested)
            {
                bool anyAvailable = false;
                foreach (var c in allClients)
                {
                    if (c.Available > 0)
                    {
                        anyAvailable = true;
                        try
                        {
                            var result = await c.ReceiveAsync(ct);
                            var text = Encoding.UTF8.GetString(result.Buffer);
                            ParseSsdpResponse(text, result.RemoteEndPoint.Address.ToString(), hostIps, dict);
                        }
                        catch { }
                    }
                }

                if (!anyAvailable)
                {
                    await Task.Delay(40, ct);
                }
            }
        }
        finally
        {
            panasonicListener?.Dispose();
            panasonicListener2?.Dispose();
            foreach (var s in senders)
            {
                try { s.Dispose(); } catch { }
            }
        }
    }

    private static void ParseSsdpResponse(string text, string senderIp, HashSet<string> hostIps, ConcurrentDictionary<string, DiscoveredCamera> dict)
    {
        try
        {
            if (hostIps.Contains(senderIp) || text.Contains("M-SEARCH"))
                return;

            if (CameraOuiDatabase.IsPcOrServerText(text))
                return;

            var lower = text.ToLowerInvariant();
            if (!lower.Contains("camera") && !lower.Contains("ipro") && !lower.Contains("panasonic") &&
                !lower.Contains("dahua") && !lower.Contains("axis") && !lower.Contains("onvif") &&
                !lower.Contains("cctv") && !lower.Contains("nvr"))
            {
                return;
            }

            string ip = senderIp;
            int port = 80;

            var locMatch = Regex.Match(text, @"Location:\s*https?://(?<host>[^:/]+)(?::(?<port>\d+))?", RegexOptions.IgnoreCase);
            if (locMatch.Success)
            {
                var rawHost = locMatch.Groups["host"].Value.Trim();
                if (IPAddress.TryParse(rawHost, out var parsedSsdpIp))
                    ip = parsedSsdpIp.ToString();
                if (int.TryParse(locMatch.Groups["port"].Value, out int p) && p > 0 && p <= 65535) port = p;
            }

            if (!IPAddress.TryParse(ip, out _) || hostIps.Contains(ip))
                return;

            string brand = CameraOuiDatabase.DetectBrandFromText(text);
            if (brand == "PC / Server")
                return;

            string model = "IP Camera";

            var serverMatch = Regex.Match(text, @"Server:\s*(?<srv>[^\r\n]+)", RegexOptions.IgnoreCase);
            if (serverMatch.Success)
            {
                var srv = serverMatch.Groups["srv"].Value.Trim();
                if (CameraOuiDatabase.IsPcOrServerText(srv))
                    return;

                if (srv.Contains("i-PRO", StringComparison.OrdinalIgnoreCase) || srv.Contains("Panasonic", StringComparison.OrdinalIgnoreCase))
                {
                    brand = "i-PRO";
                    model = srv;
                }
                else if (srv.Length > 2)
                {
                    model = srv;
                }
            }

            if (CameraOuiDatabase.IsPcOrServerText(model))
                return;

            dict.AddOrUpdate(ip,
                _ => new DiscoveredCamera
                {
                    IPAddress = ip,
                    HttpPort = port,
                    Brand = brand,
                    Model = model,
                    Protocol = "SSDP / UPnP",
                    ExtraInfo = serverMatch.Success ? serverMatch.Groups["srv"].Value.Trim() : null
                },
                (_, existing) =>
                {
                    if (existing.Brand == "Unknown" || existing.Brand == "Generic ONVIF")
                        existing.Brand = brand;
                    return existing;
                });
        }
        catch { }
    }

    // =========================================================================
    // ENGINE 5: ARH / CARMEN LPR & TRAFFIC RADARS (UDP 5000 / 5001)
    // =========================================================================
    private async Task RunArhDiscoveryAsync(
        ConcurrentDictionary<string, DiscoveredCamera> dict,
        List<IPAddress> localIps,
        HashSet<string> hostIps,
        CancellationToken ct)
    {
        const int ArhPort = 5000;
        var arhQuery = Encoding.ASCII.GetBytes("ARH_DISCOVERY_QUERY\r\n");

        var listener = CreateListener(ArhPort);
        var senders = new List<UdpClient>();

        try
        {
            var endpoints = new List<IPEndPoint>
            {
                new(IPAddress.Broadcast, ArhPort),
                new(IPAddress.Broadcast, 5001)
            };
            foreach (var bcast in CrossSubnetBroadcasts)
            {
                if (IPAddress.TryParse(bcast, out var bIp))
                {
                    endpoints.Add(new IPEndPoint(bIp, ArhPort));
                    endpoints.Add(new IPEndPoint(bIp, 5001));
                }
            }

            foreach (var ip in localIps)
            {
                try
                {
                    var sender = new UdpClient();
                    sender.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                    sender.EnableBroadcast = true;
                    sender.Client.Bind(new IPEndPoint(ip, 0));
                    senders.Add(sender);

                    foreach (var ep in endpoints)
                    {
                        try { await sender.SendAsync(arhQuery, arhQuery.Length, ep); } catch { }
                    }
                }
                catch { }
            }

            var allClients = new List<UdpClient>(senders);
            if (listener != null) allClients.Add(listener);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 2500 && !ct.IsCancellationRequested)
            {
                bool anyAvailable = false;
                foreach (var c in allClients)
                {
                    if (c.Available > 0)
                    {
                        anyAvailable = true;
                        try
                        {
                            var result = await c.ReceiveAsync(ct);
                            var senderIp = result.RemoteEndPoint.Address.ToString();
                            var rawText = Encoding.ASCII.GetString(result.Buffer);

                            if (hostIps.Contains(senderIp) || rawText.Contains("ARH_DISCOVERY_QUERY"))
                                continue;

                            dict.AddOrUpdate(senderIp,
                                _ => new DiscoveredCamera
                                {
                                    IPAddress = senderIp,
                                    Brand = "ARH / LPR",
                                    Model = "Carmen FreePlate / Traffic Radar",
                                    Protocol = "ARH-Beacon",
                                    ExtraInfo = rawText.Length > 5 ? rawText.Trim() : "ARH ANPR Camera"
                                },
                                (_, existing) =>
                                {
                                    existing.Brand = "ARH / LPR";
                                    return existing;
                                });
                        }
                        catch { }
                    }
                }

                if (!anyAvailable)
                {
                    await Task.Delay(40, ct);
                }
            }
        }
        finally
        {
            listener?.Dispose();
            foreach (var s in senders)
            {
                try { s.Dispose(); } catch { }
            }
        }
    }

    // =========================================================================
    // ENGINE 6: FAST CROSS-SUBNET ARP PROBE (Direct Layer-2 Hardware Ping)
    // =========================================================================
    private Task RunFastArpSweepAsync(
        ConcurrentDictionary<string, DiscoveredCamera> dict,
        HashSet<string> hostIps,
        HashSet<string> hostMacs,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            // Key surveillance & toll camera target IP pool
            var targetIps = new List<string>
            {
                // Top manufacturer factory defaults
                "192.168.1.64",  // Hikvision IPC default
                "192.168.1.108", // Dahua IPC default
                "192.168.0.10",  // i-PRO / Panasonic default
                "192.168.1.10",  // Axis default
                "192.168.1.100", // Hanwha default
                "192.0.0.64",    // Hikvision legacy
                "192.168.1.1", "192.168.1.2", "192.168.1.50", "192.168.1.200",
                "192.168.0.1", "192.168.0.50", "192.168.0.100",
                "192.168.2.1", "192.168.2.10", "192.168.2.50", "192.168.2.64", "192.168.2.108",
                "192.168.3.1", "192.168.3.10", "192.168.3.50", "192.168.3.64", "192.168.3.108",
                "192.168.8.1", "192.168.8.10", "192.168.8.50", "192.168.8.64", "192.168.8.108",
                // ARH Carmen / Toll Camera Subnet (172.16.1.x & 172.16.0.x)
                "172.16.1.1", "172.16.1.2", "172.16.1.10", "172.16.1.15", "172.16.1.20", "172.16.1.25", "172.16.1.50", "172.16.1.100",
                "172.16.0.1", "172.16.0.10", "172.16.0.50",
                // 10.0.0.x
                "10.0.0.1", "10.0.0.10", "10.0.0.64", "10.0.0.108"
            };

            // Also add full range 1..30 for 192.168.1.x, 192.168.2.x, and 172.16.1.x
            for (int i = 1; i <= 30; i++)
            {
                targetIps.Add($"192.168.1.{i}");
                targetIps.Add($"192.168.2.{i}");
                targetIps.Add($"172.16.1.{i}");
            }

            var uniqueTargets = targetIps.Distinct().ToList();

            Parallel.ForEach(uniqueTargets, new ParallelOptions { MaxDegreeOfParallelism = 32, CancellationToken = ct }, ipStr =>
            {
                if (ct.IsCancellationRequested) return;

                if (hostIps.Contains(ipStr)) return;

                if (IPAddress.TryParse(ipStr, out var ipAddr))
                {
                    byte[] macBytes = new byte[6];
                    uint len = 6;
                    uint dest = BitConverter.ToUInt32(ipAddr.GetAddressBytes(), 0);

                    try
                    {
                        if (SendARP(dest, 0, macBytes, ref len) == 0 && len == 6)
                        {
                            var mac = BitConverter.ToString(macBytes).Replace('-', ':').ToUpperInvariant();
                            if (mac != "00:00:00:00:00:00" && !hostMacs.Contains(mac) && !CameraOuiDatabase.IsPcOrServerMac(mac))
                            {
                                var vendor = CameraOuiDatabase.Lookup(mac);
                                if (vendor != null)
                                {
                                    dict.AddOrUpdate(ipStr,
                                        _ => new DiscoveredCamera
                                        {
                                            IPAddress = ipStr,
                                            MACAddress = mac,
                                            Brand = vendor.Brand,
                                            Model = $"{vendor.CompanyName} ({vendor.Category})",
                                            Protocol = "Layer-2 ARP Probe",
                                            ExtraInfo = $"{vendor.CompanyName} ({vendor.Category})"
                                        },
                                        (_, existing) =>
                                        {
                                            existing.MACAddress = mac;
                                            if (existing.Brand == "Unknown" || existing.Brand == "Generic ONVIF")
                                                existing.Brand = vendor.Brand;
                                            return existing;
                                        });
                                }
                            }
                        }
                    }
                    catch { }
                }
            });
        }, ct);
    }

    // =========================================================================
    // ENGINE 7: LOCAL ARP CACHE SCANNER
    // =========================================================================
    private Task ScanArpCacheForCamerasAsync(
        ConcurrentDictionary<string, DiscoveredCamera> dict,
        HashSet<string> hostIps,
        HashSet<string> hostMacs,
        CancellationToken ct)
    {
        return Task.Run(() =>
        {
            try
            {
                using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
                {
                    FileName = "arp",
                    Arguments = "-a",
                    RedirectStandardOutput = true,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                });

                if (process == null) return;

                var output = process.StandardOutput.ReadToEnd();
                process.WaitForExit(1000);

                var lines = output.Split('\n', StringSplitOptions.RemoveEmptyEntries);
                foreach (var line in lines)
                {
                    if (ct.IsCancellationRequested) break;

                    var parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length >= 2 && IPAddress.TryParse(parts[0], out var parsedIp))
                    {
                        var ipStr = parsedIp.ToString();
                        var macStr = parts[1].Replace('-', ':').ToUpperInvariant();

                        if (hostIps.Contains(ipStr) || hostMacs.Contains(macStr))
                            continue;

                        if (macStr.Length == 17)
                        {
                            if (CameraOuiDatabase.IsPcOrServerMac(macStr))
                                continue;

                            var vendor = CameraOuiDatabase.Lookup(macStr);
                            if (vendor != null)
                            {
                                dict.AddOrUpdate(ipStr,
                                    _ => new DiscoveredCamera
                                    {
                                        IPAddress = ipStr,
                                        MACAddress = macStr,
                                        Brand = vendor.Brand,
                                        Model = $"{vendor.CompanyName} ({vendor.Category})",
                                        Protocol = "ARP / OUI Lookup",
                                        ExtraInfo = $"{vendor.CompanyName} ({vendor.Category})"
                                    },
                                    (_, existing) =>
                                    {
                                        existing.MACAddress = macStr;
                                        if (existing.Brand == "Unknown" || existing.Brand == "Generic ONVIF")
                                            existing.Brand = vendor.Brand;
                                        if (existing.Model == "IP Camera")
                                            existing.Model = $"{vendor.CompanyName} ({vendor.Category})";
                                        return existing;
                                    });
                            }
                        }
                    }
                }
            }
            catch { }
        }, ct);
    }

    // =========================================================================
    // HELPER METHODS
    // =========================================================================
    private static HashSet<string> GetAllHostIps()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "127.0.0.1",
            "::1",
            "0.0.0.0"
        };

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                var ipProps = ni.GetIPProperties();
                foreach (var u in ipProps.UnicastAddresses)
                {
                    set.Add(u.Address.ToString());
                }
            }
        }
        catch { }

        return set;
    }

    private static HashSet<string> GetAllHostMacs()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                var bytes = ni.GetPhysicalAddress().GetAddressBytes();
                if (bytes != null && bytes.Length == 6)
                {
                    var mac = string.Join(":", bytes.Select(b => b.ToString("X2")));
                    if (mac != "00:00:00:00:00:00")
                    {
                        set.Add(mac);
                    }
                }
            }
        }
        catch { }

        return set;
    }

    private static List<(IPAddress Ip, IPAddress Mask)> GetAllLocalSubnets(string? requestedIp)
    {
        var list = new List<(IPAddress Ip, IPAddress Mask)>();
        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Ppp)
                    continue;

                var desc = ni.Description.ToLowerInvariant();
                var name = ni.Name.ToLowerInvariant();
                if (desc.Contains("tailscale") || desc.Contains("wireguard") || desc.Contains("tap-") ||
                    desc.Contains("wsl") || desc.Contains("hyper-v") || name.Contains("tailscale"))
                    continue;

                var ipProps = ni.GetIPProperties();
                foreach (var u in ipProps.UnicastAddresses)
                {
                    if (u.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        var ipStr = u.Address.ToString();
                        if (string.IsNullOrWhiteSpace(requestedIp))
                        {
                            if (!ipStr.StartsWith("169.254."))
                                list.Add((u.Address, u.IPv4Mask));
                        }
                        else if (ipStr == requestedIp)
                        {
                            list.Add((u.Address, u.IPv4Mask));
                        }
                    }
                }
            }
        }
        catch { }

        return list;
    }

    private static List<IPAddress> GetActiveLocalIps(string? requestedIp)
    {
        var ips = new List<IPAddress>();
        if (!string.IsNullOrWhiteSpace(requestedIp) && IPAddress.TryParse(requestedIp, out var rIp))
        {
            ips.Add(rIp);
            return ips;
        }

        try
        {
            foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Tunnel ||
                    ni.NetworkInterfaceType == NetworkInterfaceType.Ppp)
                    continue;

                var desc = ni.Description.ToLowerInvariant();
                var name = ni.Name.ToLowerInvariant();
                if (desc.Contains("tailscale") || desc.Contains("wireguard") || desc.Contains("tap-") ||
                    desc.Contains("wsl") || desc.Contains("hyper-v") || name.Contains("tailscale"))
                    continue;

                var ipProps = ni.GetIPProperties();
                foreach (var u in ipProps.UnicastAddresses)
                {
                    if (u.Address.AddressFamily == AddressFamily.InterNetwork)
                    {
                        var s = u.Address.ToString();
                        if (!s.StartsWith("169.254.") && !s.StartsWith("127."))
                            ips.Add(u.Address);
                    }
                }
            }
        }
        catch { }

        if (ips.Count == 0) ips.Add(IPAddress.Any);
        return ips;
    }

    private static bool IsInAnyLocalSubnet(IPAddress camIp, List<(IPAddress Ip, IPAddress Mask)> localSubnets)
    {
        foreach (var (localIp, mask) in localSubnets)
        {
            if (IsInSameSubnet(camIp, localIp, mask))
                return true;
        }
        return false;
    }

    private static bool IsInSameSubnet(IPAddress ip1, IPAddress ip2, IPAddress mask)
    {
        byte[] b1 = ip1.GetAddressBytes();
        byte[] b2 = ip2.GetAddressBytes();
        byte[] m = mask.GetAddressBytes();

        for (int i = 0; i < 4; i++)
        {
            if ((b1[i] & m[i]) != (b2[i] & m[i]))
                return false;
        }

        return true;
    }

    private static string? FormatMac(string? mac)
    {
        if (string.IsNullOrWhiteSpace(mac)) return null;
        var clean = mac.Replace(":", "").Replace("-", "").Trim().ToUpperInvariant();
        if (clean.Length == 12)
        {
            return $"{clean[0..2]}:{clean[2..4]}:{clean[4..6]}:{clean[6..8]}:{clean[8..10]}:{clean[10..12]}";
        }
        return mac;
    }

    private static string BuildRtspUrl(DiscoveredCamera cam)
    {
        var brand = cam.Brand.ToLowerInvariant();
        if (brand.Contains("dahua"))
            return $"rtsp://{cam.IPAddress}:{cam.RtspPort}/cam/realmonitor?channel=1&subtype=0";

        if (brand.Contains("ipro") || brand.Contains("panasonic"))
            return $"rtsp://{cam.IPAddress}:{cam.RtspPort}/MediaInput/stream_1";

        if (brand.Contains("hikvision"))
            return $"rtsp://{cam.IPAddress}:{cam.RtspPort}/Streaming/Channels/101";

        if (brand.Contains("axis"))
            return $"rtsp://{cam.IPAddress}:{cam.RtspPort}/axis-media/media.amp";

        return $"rtsp://{cam.IPAddress}:{cam.RtspPort}/live";
    }
}
