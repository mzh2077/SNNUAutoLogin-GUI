using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;

namespace SNNUAutoLogin.Services;

/// <summary>
/// 接入方式识别实现。
///
/// 这里踩过的坑（都是本机实测出来的）：
///   1. 「状态是 Up 的网卡」不等于「有效的接入网卡」—— 虚拟隧道网卡同样是 Up；
///   2. 「默认路由走的网卡」也不等于「有效的接入网卡」—— 隧道网卡会占着默认路由；
///   3. WLAN 接口的 GUID 和 .NET 的 NetworkInterface.Id 是同一个值，
///      所以 SSID ↔ 网卡可以直接对齐，不必去啃 IP_ADAPTER_ADDRESSES 那个变长结构。
///
/// 因此判定分两层：先筛出「物理网卡候选集」，多候选时再用路由择优。
/// </summary>
public sealed class NetworkAccessService : INetworkAccessService
{
    /// <summary>判定结果的缓存时长。网卡状态变化有延迟，几秒的缓存能挡掉大部分重复读取。</summary>
    private static readonly TimeSpan CacheTtl = TimeSpan.FromSeconds(5);

    /// <summary>
    /// SSID 的缓存时长。比网卡判定长得多 —— 读 SSID 要敲 WLAN 服务，
    /// 巡检一轮（默认 8 秒）就读一次会让安全软件不停地报「读取无线/位置信息」。
    /// 真正的换网会触发 NetworkAddressChanged，那条路径会调 <see cref="Invalidate"/> 清掉缓存。
    /// </summary>
    private static readonly TimeSpan SsidCacheTtl = TimeSpan.FromSeconds(15);
    private const uint ErrorAccessDenied = 5;
    private long _lastWlanScanTick;

    /// <summary>择优时用来问路由的目��地址：门户所在的内网地址。</summary>
    private const string RouteProbeHost = "202.117.144.205";


    private readonly object _gate = new();
    private NetworkAccessInfo? _cached;
    private string? _cachedInterfaceId;

    /// <summary>上次真正向 WLAN 服务读 SSID 的时间（默认值表示还没读过）。</summary>
    private DateTime _ssidAt;

    /// <summary>当前缓存里是否已经带过 SSID 字段（区分「读不到」和「压根没读」）。</summary>
    private bool _cachedHasSsid;

    public void Invalidate()
    {
        lock (_gate)
        {
            _cached = null;
            _cachedInterfaceId = null;
            _ssidAt = default;
            _cachedHasSsid = false;
        }
    }

    public NetworkAccessInfo GetCached()
    {
        lock (_gate)
        {
            return _cached ?? new NetworkAccessInfo
            {
                Kind = NetworkAccessKind.Unknown,
                At = DateTime.MinValue,
                InterfaceDescription = ""
            };
        }
    }

    public bool IsCacheFresh(bool withSsid)
    {
        lock (_gate)
        {
            if (_cached is null || DateTime.Now - _cached.At >= CacheTtl) return false;
            if (!withSsid || _cached.Kind != NetworkAccessKind.Wireless) return true;
            return _cachedHasSsid && DateTime.Now - _ssidAt < SsidCacheTtl;
        }
    }

    public NetworkAccessInfo GetCurrent() => Get(withSsid: false);

    public NetworkAccessInfo GetCurrentWithSsid() => Get(withSsid: true);

    private NetworkAccessInfo Get(bool withSsid)
    {
        lock (_gate)
        {
            var now = DateTime.Now;

            if (_cached is not null && now - _cached.At < CacheTtl)
            {
                // 不需要 SSID：缓存直接可用
                if (!withSsid) return _cached;

                // 需要 SSID：非无线本来就没有 SSID；无线则看 SSID 缓存期与缓存内容
                if (_cached.Kind != NetworkAccessKind.Wireless) return _cached;
                if (_cachedHasSsid && now - _ssidAt < SsidCacheTtl) return _cached;
            }

            var (info, interfaceId, hasSsid) = Detect(withSsid, now);
            _cached = info;
            _cachedInterfaceId = interfaceId;
            _cachedHasSsid = hasSsid;
            return info;
        }
    }

    private (NetworkAccessInfo Info, string? InterfaceId, bool HasSsid) Detect(bool withSsid, DateTime now)
    {
        var candidates = PhysicalCandidates();

        if (candidates.Count == 0)
        {
            return (new NetworkAccessInfo
            {
                Kind = NetworkAccessKind.Unknown,
                At = now,
                InterfaceDescription = ""
            }, null, false);
        }

        NetworkInterface chosen = candidates.Count == 1 ? candidates[0] : ChooseByRoute(candidates);

        var kind = chosen.NetworkInterfaceType == NetworkInterfaceType.Wireless80211
            ? NetworkAccessKind.Wireless
            : NetworkAccessKind.Wired;

        var info = new NetworkAccessInfo
        {
            Kind = kind,
            At = now,
            InterfaceDescription = chosen.Description
        };

        // 不是无线、或者调用方不需要 SSID（没有按 SSID 匹配的规则）时，
        // 完全不去碰 wlanapi —— 那是最容易被安全软件记成「读取位置信息」的一步。
        if (kind != NetworkAccessKind.Wireless || !withSsid)
        {
            // 若仍是同一张无线网卡且 SSID 仍在 SsidCacheTtl 内，顺带保留已缓存的 SSID 避免丢弃缓存
            if (kind == NetworkAccessKind.Wireless && _cached is not null && _cachedHasSsid
                && string.Equals(_cachedInterfaceId, chosen.Id, StringComparison.OrdinalIgnoreCase)
                && now - _ssidAt < SsidCacheTtl)
            {
                return (info with
                {
                    Ssid = _cached.Ssid,
                    SsidReliable = _cached.SsidReliable,
                    SsidAccessDenied = _cached.SsidAccessDenied
                }, chosen.Id, true);
            }
            return (info, chosen.Id, false);
        }

        // 网卡缓存（5s）过期但仍在 SSID 缓存期（15s）内且是同一张无线网卡：复用 SSID，不必每轮巡检都敲 WLAN 服务
        if (_cached is not null && _cachedHasSsid
            && string.Equals(_cachedInterfaceId, chosen.Id, StringComparison.OrdinalIgnoreCase)
            && now - _ssidAt < SsidCacheTtl)
        {
            return (info with
            {
                Ssid = _cached.Ssid,
                SsidReliable = _cached.SsidReliable,
                SsidAccessDenied = _cached.SsidAccessDenied
            }, chosen.Id, true);
        }

        var (ssid, reliable, accessDenied) = ReadSsid(chosen.Id);
        _ssidAt = DateTime.Now;
        return (info with { Ssid = ssid, SsidReliable = reliable, SsidAccessDenied = accessDenied }, chosen.Id, true);
    }

    /// <summary>
    /// 筛出「可能承载校园网接入」的物理网卡。
    ///
    /// 判据：类型是 Ethernet / Wireless80211（虚拟隧道、蓝牙、Loopback 的类型都不是这两个）
    /// + 状态 Up + 描述不含虚拟适配器关键字 + 有非链路本地的 IPv4 + 有默认网关。
    /// </summary>
    internal static List<NetworkInterface> PhysicalCandidates()
    {
        var list = new List<NetworkInterface>();

        NetworkInterface[] interfaces;
        try
        {
            interfaces = NetworkInterface.GetAllNetworkInterfaces();
        }
        catch
        {
            return list;
        }

        foreach (var ni in interfaces)
        {
            try
            {
                if (ni.NetworkInterfaceType is not (NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211))
                    continue;

                if (ni.OperationalStatus != OperationalStatus.Up) continue;

                if (PhysicalNetworkSelector.IsVirtualAdapterDescription(ni.Description)) continue;

                if (!HasUsableIpv4(ni)) continue;

                if (!HasDefaultGateway(ni)) continue;

                list.Add(ni);
            }
            catch
            {
                // 网卡状态切换（如漫游/休眠唤醒/虚拟网卡重建）时可能短暂抛 NetworkInformationException
            }
        }

        return list;
    }

    /// <summary>是否有非链路本地、非回环的 IPv4 地址。</summary>
    private static bool HasUsableIpv4(NetworkInterface ni)
    {
        try
        {
            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                if (IPAddress.IsLoopback(ua.Address)) continue;

                var b = ua.Address.GetAddressBytes();
                if (b[0] == 169 && b[1] == 254) continue;   // 链路本地（没拿到 DHCP 地址时的自动私有地址）

                return true;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[NetworkAccess] HasUsableIpv4({ni.Name}): {ex.Message}");
        }
        return false;
    }

    /// <summary>是否有默认网关（能上网的网卡才有网关）。</summary>
    private static bool HasDefaultGateway(NetworkInterface ni)
    {
        try
        {
            foreach (var gw in ni.GetIPProperties().GatewayAddresses)
            {
                if (gw.Address is null) continue;
                if (gw.Address.AddressFamily != AddressFamily.InterNetwork) continue;

                var b = gw.Address.GetAddressBytes();
                if (b[0] == 0 && b[1] == 0 && b[2] == 0 && b[3] == 0) continue;

                return true;
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[NetworkAccess] HasDefaultGateway({ni.Name}): {ex.Message}");
        }
        return false;
    }

    /// <summary>
    /// 多个候选时的择优：
    /// 先问系统「去门户地址该走哪块网卡」，命中候选集就用它；
    /// 没命中（多半是路由指向了虚拟隧道）则退回到「IPv4 接口度量最小者」。
    /// </summary>
    private static NetworkInterface ChooseByRoute(List<NetworkInterface> candidates)
    {
        try
        {
            var best = BestInterfaceIndex(IPAddress.Parse(RouteProbeHost));
            if (best is not null)
            {
                foreach (var ni in candidates)
                {
                    var idx = ni.GetIPProperties().GetIPv4Properties()?.Index;
                    if (idx is not null && idx.Value == best.Value)
                        return ni;
                }
            }
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[NetworkAccess] ChooseByRoute: {ex.Message}");
        }

        // 退化路径：按 IPv4 接口实际路由度量择优（度量越小越优先）
        NetworkInterface? fallback = null;
        uint bestMetric = uint.MaxValue;

        foreach (var ni in candidates)
        {
            try
            {
                var v4 = ni.GetIPProperties().GetIPv4Properties();
                if (v4 is null) continue;
                uint metric = GetInterfaceMetric((uint)v4.Index) ?? (ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 1000u : 2000u);
                if (metric < bestMetric)
                {
                    bestMetric = metric;
                    fallback = ni;
                }
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[NetworkAccess] GetInterfaceMetric({ni.Name}): {ex.Message}");
            }
        }

        return fallback ?? candidates[0];
    }

    private static uint? GetInterfaceMetric(uint interfaceIndex)
    {
        try
        {
            var row = new MibIpInterfaceRow();
            InitializeIpInterfaceEntry(ref row);
            row.Family = 2; // AF_INET
            row.InterfaceIndex = interfaceIndex;
            return GetIpInterfaceEntry(ref row) == 0 ? row.Metric : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// GetBestInterfaceEx：传目标地址，问系统路由会用哪块网卡。
    ///
    /// 必须传 16 字节的 sockaddr_in（AF_INET + 端口 + 4 字节地址），
    /// 只塞 4 字节地址会直接返回错误 87（参数无效）。
    /// </summary>
    internal static uint? BestInterfaceIndex(IPAddress destination)
    {
        try
        {
            var raw = destination.GetAddressBytes();
            if (raw.Length != 4) return null;

            var sockaddr = new byte[16];
            sockaddr[0] = 2; sockaddr[1] = 0;    // AF_INET
            sockaddr[2] = 0; sockaddr[3] = 0;    // 端口 0
            Buffer.BlockCopy(raw, 0, sockaddr, 4, 4);

            uint index;
            uint rc = GetBestInterfaceEx(sockaddr, out index);
            return rc == 0 ? index : null;
        }
        catch
        {
            return null;
        }
    }

    // ────────────────────────── SSID 读取 ──────────────────────────

    /// <summary>
    /// 读取当前无线连接的 SSID。
    ///
    /// WLAN API 的连接属性是变长结构（SSID 长度不固定），
    /// 所以全程按字节缓冲区手工解析 —— 用固定 StructLayout 去套会让后面的字段全部错位。
    /// </summary>
    internal static (string Ssid, bool Reliable, bool AccessDenied) ReadSsid(string? interfaceId)
    {
        if (string.IsNullOrWhiteSpace(interfaceId)) return ("", false, false);

        if (!Guid.TryParse(interfaceId.Trim('{', '}'), out var want)) return ("", false, false);

        IntPtr client = IntPtr.Zero;
        IntPtr list = IntPtr.Zero;
        try
        {
            uint negotiated;
            uint rc = WlanOpenHandle(2, IntPtr.Zero, out negotiated, out client);
            if (rc != 0) return ("", false, rc == ErrorAccessDenied);

            rc = WlanEnumInterfaces(client, IntPtr.Zero, out list);
            if (rc != 0 || list == IntPtr.Zero) return ("", false, rc == ErrorAccessDenied);

            int items = Marshal.ReadInt32(list, 0);
            if (items <= 0) return ("", false, false);

            const int headerSize = 8;      // dwNumberOfItems + dwIndex
            const int itemSize = 532;      // GUID(16) + WCHAR[256](512) + isState(4)

            for (int i = 0; i < items; i++)
            {
                IntPtr item = list + headerSize + i * itemSize;

                var guidBytes = new byte[16];
                Marshal.Copy(item, guidBytes, 0, 16);
                var guid = new Guid(guidBytes);

                if (guid != want) continue;

                return ReadSsidFromHandle(client, guid);
            }

            return ("", false, false);
        }
        catch
        {
            return ("", false, false);
        }
        finally
        {
            if (list != IntPtr.Zero)
            {
                try { WlanFreeMemory(list); } catch { }
            }
            if (client != IntPtr.Zero)
            {
                try { _ = WlanCloseHandle(client, IntPtr.Zero); } catch { }
            }
        }
    }

    /// <summary>向 WLAN 服务查询某接口的当前连接属性并解析 SSID。</summary>
    private static (string Ssid, bool Reliable, bool AccessDenied) ReadSsidFromHandle(IntPtr client, Guid guid)
    {
        IntPtr data = IntPtr.Zero;
        try
        {
            uint size;
            uint opcode;

            // WlanQueryInterface 的 ppData 是 out 参数：WLAN 服务总会自己分配并填充，
            // 传 NULL 只是说「不要把指针给我」。实测一次调用就能同时拿到 size 和内容，
            // 所以不需要「先问长度再取数据」跑两遍 —— 两遍会把第一次分配的内存漏掉。
            uint rc = WlanQueryInterface(client, ref guid, CurrentConnectionOpcode,
                IntPtr.Zero, out size, out data, out opcode);
            if (rc != 0 || size == 0 || data == IntPtr.Zero) return ("", false, rc == ErrorAccessDenied);

            var bytes = new byte[size];
            Marshal.Copy(data, bytes, 0, (int)size);

            var (ssid, reliable) = ParseSsid(bytes);
            return (ssid, reliable, false);
        }
        catch
        {
            return ("", false, false);
        }
        finally
        {
            // WLAN 服务分配的内存只能用 WlanFreeMemory 释放
            if (data != IntPtr.Zero)
            {
                try { WlanFreeMemory(data); } catch { }
            }
        }
    }

    /// <summary>
    /// 从连接属性缓冲里取 SSID。
    ///
    /// WLAN_CONNECTION_ATTRIBUTES 的实际布局（本机 wlanapi 实测确认）：
    ///   isState(4) | mode(4) | profileName[256] WCHAR(512) | WLAN_ASSOCIATION_ATTRIBUTES
    ///   其中 DOT11_SSID{ uSSIDLength(4), ucSSID[1..32] } 落在偏移 520。
    ///
    /// 注意 offset 8 是 profileName 的**头**，不是 SSID 长度 —— 那里是 UTF-16 的
    /// 「m」= 6D-00-…，按长度读会得到 109，直接被 1..32 的校验挡掉。
    /// 这也是先前「拿不到 SSID」的根因：opcode 取错（4 是 radio_state），
    /// 偏移也取错（8 是 profileName 起点）。
    ///
    /// 规范偏移失败时再全缓冲扫描兜底 —— 只接受「长度合理 + 全是可打印 ASCII」的组合，
    /// 宁可取不到也不让垃圾字节变成 SSID 去参与规则匹配。
    /// </summary>
    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);

    internal static (string Ssid, bool Reliable) ParseSsid(byte[] buffer)
    {
        if (buffer is null || buffer.Length < 16) return ("", false);

        // 规范位置：DOT11_SSID.uSSIDLength（允许合法 UTF-8，支持中文 SSID）
        if (TryReadSsidAt(buffer, SsidLengthOffset, allowUtf8: true, out var ssid)) return (ssid, true);

        // 兜底：全缓冲扫描（仅接受可打印 ASCII，避免把任意二进制片段误判为 SSID）
        for (int off = 4; off + 4 <= buffer.Length; off += 4)
        {
            if (off == SsidLengthOffset) continue;
            if (TryReadSsidAt(buffer, off, allowUtf8: false, out var alt)) return (alt, true);
        }

        return ("", false);
    }

    /// <summary>
    /// 扫描并列出当前所有无线网卡可见的 Wi-Fi SSID 列表（按需要触发一次硬件扫描）。
    /// </summary>
    public IReadOnlyList<AvailableWifiNetwork> GetAvailableWifiNetworks(bool triggerScan = false, bool forceScan = false)
    {
        var results = new List<AvailableWifiNetwork>();
        IntPtr client = IntPtr.Zero;
        IntPtr ifList = IntPtr.Zero;
        try
        {
            uint rc = WlanOpenHandle(2, IntPtr.Zero, out _, out client);
            if (rc != 0 || client == IntPtr.Zero) return results;

            rc = WlanEnumInterfaces(client, IntPtr.Zero, out ifList);
            if (rc != 0 || ifList == IntPtr.Zero) return results;

            int items = Marshal.ReadInt32(ifList, 0);
            if (items <= 0) return results;

            long now = Environment.TickCount64;
            bool shouldScan = forceScan
                || (triggerScan
                    && (System.Threading.Volatile.Read(ref _lastWlanScanTick) == 0
                        || now - System.Threading.Volatile.Read(ref _lastWlanScanTick) >= 30_000));
            if (shouldScan)
                System.Threading.Volatile.Write(ref _lastWlanScanTick, now);

            const int headerSize = 8;
            const int itemSize = 532;
            const int networkHeaderSize = 8;
            const int networkItemSize = 628;

            for (int i = 0; i < items; i++)
            {
                IntPtr item = ifList + headerSize + i * itemSize;
                var guidBytes = new byte[16];
                Marshal.Copy(item, guidBytes, 0, 16);
                var guid = new Guid(guidBytes);

                if (shouldScan)
                {
                    try { _ = WlanScan(client, ref guid, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero); } catch { }
                }

                IntPtr netList = IntPtr.Zero;
                try
                {
                    if (WlanGetAvailableNetworkList(client, ref guid, 0, IntPtr.Zero, out netList) != 0
                        || netList == IntPtr.Zero)
                        continue;

                    int netCount = Marshal.ReadInt32(netList, 0);
                    for (int n = 0; n < netCount; n++)
                    {
                        IntPtr netPtr = netList + networkHeaderSize + n * networkItemSize;
                        var buf = new byte[networkItemSize];
                        Marshal.Copy(netPtr, buf, 0, networkItemSize);

                        if (!TryReadSsidAt(buf, 512, allowUtf8: true, out var ssid))
                            continue;

                        string profileName = Encoding.Unicode.GetString(buf, 0, 512).Split('\0')[0].Trim();
                        bool connectable = BitConverter.ToInt32(buf, 556) != 0;
                        uint quality = BitConverter.ToUInt32(buf, 604);
                        bool securityEnabled = BitConverter.ToInt32(buf, 608) != 0;
                        uint flags = BitConverter.ToUInt32(buf, 620);
                        bool isConnected = (flags & 0x1u) != 0;
                        bool hasProfile = (flags & 0x2u) != 0 && profileName.Length > 0;

                        results.Add(new AvailableWifiNetwork(
                            guid,
                            ssid,
                            profileName,
                            hasProfile,
                            isConnected,
                            connectable,
                            !securityEnabled,
                            quality));
                    }
                }
                finally
                {
                    if (netList != IntPtr.Zero) { try { WlanFreeMemory(netList); } catch { } }
                }
            }
        }
        catch
        {
        }
        finally
        {
            if (ifList != IntPtr.Zero) { try { WlanFreeMemory(ifList); } catch { } }
            if (client != IntPtr.Zero) { try { _ = WlanCloseHandle(client, IntPtr.Zero); } catch { } }
        }
        return results;
    }

    /// <summary>尝试将指定无线网卡连接到目标 Wi-Fi。</summary>
    public bool TryConnectWifi(AvailableWifiNetwork network)
    {
        if (network is null || string.IsNullOrWhiteSpace(network.Ssid))
            return false;

        IntPtr client = IntPtr.Zero;
        IntPtr ssidPtr = IntPtr.Zero;
        try
        {
            uint rc = WlanOpenHandle(2, IntPtr.Zero, out _, out client);
            if (rc != 0 || client == IntPtr.Zero) return false;

            var guid = network.InterfaceGuid;
            var param = new WlanConnectionParameters
            {
                dot11BssType = 3 // dot11_bss_type_any
            };

            if (network.HasProfile && !string.IsNullOrWhiteSpace(network.ProfileName))
            {
                param.wlanConnectionMode = 0; // wlan_connection_mode_profile
                param.strProfile = network.ProfileName;
            }
            else if (network.IsOpenNetwork)
            {
                byte[] ssidBytes = Encoding.UTF8.GetBytes(network.Ssid.Trim());
                if (ssidBytes.Length is < 1 or > 32) return false;

                var dot11Ssid = new byte[36];
                BitConverter.GetBytes(ssidBytes.Length).CopyTo(dot11Ssid, 0);
                Buffer.BlockCopy(ssidBytes, 0, dot11Ssid, 4, ssidBytes.Length);
                ssidPtr = Marshal.AllocHGlobal(36);
                Marshal.Copy(dot11Ssid, 0, ssidPtr, 36);

                param.wlanConnectionMode = 3; // wlan_connection_mode_discovery_unsecure
                param.pDot11Ssid = ssidPtr;
            }
            else
            {
                return false;
            }

            return WlanConnect(client, ref guid, ref param, IntPtr.Zero) == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (ssidPtr != IntPtr.Zero) Marshal.FreeHGlobal(ssidPtr);
            if (client != IntPtr.Zero) { try { _ = WlanCloseHandle(client, IntPtr.Zero); } catch { } }
        }
    }

    private static bool TryReadSsidAt(byte[] buffer, int lengthOffset, bool allowUtf8, out string ssid)
    {
        ssid = "";

        if (lengthOffset < 0 || lengthOffset + 4 > buffer.Length) return false;

        int len = BitConverter.ToInt32(buffer, lengthOffset);
        if (len is < 1 or > 32) return false;

        int start = lengthOffset + 4;
        if (start + len > buffer.Length) return false;

        for (int i = 0; i < len; i++)
        {
            byte b = buffer[start + i];
            // 合法 SSID 不包含 ASCII 控制字符
            if (b < 0x20 || b == 0x7F) return false;
            if (!allowUtf8 && b > 0x7E) return false;
        }

        if (!allowUtf8)
        {
            ssid = Encoding.ASCII.GetString(buffer, start, len);
            return true;
        }

        try
        {
            ssid = StrictUtf8.GetString(buffer, start, len);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    // ────────────────────────── P/Invoke ──────────────────────────

    /// <summary>
    /// wlan_intf_opcode_current_connection：当前连接的属性（含 SSID）。
    ///
    /// 注意这个值是 **7**，不是 4 —— 4 是 wlan_intf_opcode_radio_state。
    /// 本机实测：opcode 4 返回 772 字节、outOpcode=2（radio_state 的形状），
    /// 里面根本没有 SSID；opcode 7 返回 604 字节，偏移 520 处才是 DOT11_SSID。
    /// </summary>
    private const uint CurrentConnectionOpcode = 7;

    /// <summary>DOT11_SSID.uSSIDLength 在 WLAN_CONNECTION_ATTRIBUTES 缓冲里的偏移。</summary>
    private const int SsidLengthOffset = 520;

    /// <summary>
    /// WLAN 原始探针：把 wlanapi 返回的连接属性缓冲原样打印出来。
    ///
    /// 只做诊断用 —— 结构布局在不同 Windows 版本上不一致，必须看原始字节才能定
    /// SSID 到底在哪个偏移，而不是靠猜。
    /// </summary>
    internal static string DumpWlanBuffer()
    {
        var sb = new StringBuilder();

        IntPtr client = IntPtr.Zero;
        IntPtr list = IntPtr.Zero;

        try
        {
            uint negotiated;
            uint rc = WlanOpenHandle(2, IntPtr.Zero, out negotiated, out client);
            sb.AppendLine($"WlanOpenHandle rc={rc} negotiated={negotiated}");
            if (rc != 0) return sb.ToString();

            rc = WlanEnumInterfaces(client, IntPtr.Zero, out list);
            sb.AppendLine($"WlanEnumInterfaces rc={rc}");
            if (rc != 0 || list == IntPtr.Zero) return sb.ToString();

            int items = Marshal.ReadInt32(list, 0);
            sb.AppendLine($"链表头条数={items}");
            if (items <= 0) return sb.ToString();

            const int headerSize = 8;
            const int itemSize = 532;

            for (int i = 0; i < items; i++)
            {
                IntPtr item = list + headerSize + i * itemSize;
                var guidBytes = new byte[16];
                Marshal.Copy(item, guidBytes, 0, 16);
                var guid = new Guid(guidBytes);

                sb.AppendLine($"── 接口[{i}] GUID={guid}");

                // 枚举描述（偏移 16 起，256 个 WCHAR）
                var desc = new byte[512];
                Marshal.Copy(item + 16, desc, 0, 512);
                sb.AppendLine($"   描述={Encoding.Unicode.GetString(desc).TrimEnd('\0')}");

                // 枚举 isState（偏移 16+512）
                sb.AppendLine($"   isState={Marshal.ReadInt32(item, 16 + 512)}");

                DumpOpcode(client, guid, CurrentConnectionOpcode, "current_connection(7)", sb);
                DumpOpcode(client, guid, 4, "radio_state(4)", sb);
                DumpOpcode(client, guid, 1, "interface_state", sb);
            }

            return sb.ToString();
        }
        catch (Exception ex)
        {
            sb.AppendLine($"异常: {ex.GetType().Name} {ex.Message}");
            return sb.ToString();
        }
        finally
        {
            if (list != IntPtr.Zero) { try { WlanFreeMemory(list); } catch { } }
            if (client != IntPtr.Zero) { try { _ = WlanCloseHandle(client, IntPtr.Zero); } catch { } }
        }
    }

    /// <summary>查询一个 opcode，并把返回缓冲的十六进制与可打印字符原样列出。</summary>
    private static void DumpOpcode(IntPtr client, Guid guid, uint opcode, string label, StringBuilder sb)
    {
        IntPtr data = IntPtr.Zero;
        try
        {
            uint size;
            uint outOpcode;

            uint rc = WlanQueryInterface(client, ref guid, opcode, IntPtr.Zero, out size, out data, out outOpcode);
            sb.AppendLine($"   [{label}] rc={rc} size={size} outOpcode={outOpcode}");
            if (rc != 0 || size == 0 || data == IntPtr.Zero) return;

            var bytes = new byte[(int)size];
            Marshal.Copy(data, bytes, 0, (int)size);

            sb.AppendLine($"   [{label}] 十六进制（前 64 字节）:");
            sb.AppendLine($"      {BitConverter.ToString(bytes, 0, Math.Min(64, bytes.Length))}");

            sb.AppendLine($"   [{label}] 按长度字段扫描（找 uSSIDLength=1..32 的位置）:");
            for (int off = 0; off + 4 <= bytes.Length; off += 4)
            {
                int len = BitConverter.ToInt32(bytes, off);
                if (len is < 1 or > 32) continue;
                if (off + 4 + len > bytes.Length) continue;
                bool printable = true;
                for (int k = 0; k < len; k++)
                {
                    byte b = bytes[off + 4 + k];
                    if (b < 0x20 || b > 0x7E) { printable = false; break; }
                }
                if (!printable) continue;
                sb.AppendLine($"      offset {off}: len={len} value=\"{Encoding.ASCII.GetString(bytes, off + 4, len)}\"");
            }

            sb.AppendLine($"   [{label}] 全部可打印 ASCII 片段（长度>=3）:");
            {
                int run = 0;
                for (int k = 0; k < bytes.Length; k++)
                {
                    byte b = bytes[k];
                    if (b >= 0x20 && b <= 0x7E) { run++; continue; }
                    if (run >= 3) sb.AppendLine($"      offset {k - run}: \"{Encoding.ASCII.GetString(bytes, k - run, run)}\"");
                    run = 0;
                }
                if (run >= 3) sb.AppendLine($"      offset {bytes.Length - run}: \"{Encoding.ASCII.GetString(bytes, bytes.Length - run, run)}\"");
            }

            var (ssid, ok) = ParseSsid(bytes);
            sb.AppendLine($"   [{label}] ParseSsid -> ssid=\"{ssid}\" reliable={ok}");
        }
        catch (Exception ex)
        {
            sb.AppendLine($"   [{label}] 异常 {ex.GetType().Name} {ex.Message}");
        }
        finally
        {
            if (data != IntPtr.Zero) { try { WlanFreeMemory(data); } catch { } }
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct MibIpInterfaceRow
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(16)] public uint InterfaceIndex;
        [FieldOffset(148)] public uint Metric;
    }

    [DllImport("iphlpapi.dll")]
    private static extern void InitializeIpInterfaceEntry(ref MibIpInterfaceRow row);

    [DllImport("iphlpapi.dll")]
    private static extern uint GetIpInterfaceEntry(ref MibIpInterfaceRow row);

    [DllImport("iphlpapi.dll", SetLastError = true)]
    private static extern uint GetBestInterfaceEx(byte[] pDestinationAddress, out uint pdwBestIfIndex);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanOpenHandle(uint dwClientVersion, IntPtr pReserved,
        out uint pdwNegotiatedVersion, out IntPtr phClientHandle);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanCloseHandle(IntPtr hClientHandle, IntPtr pReserved);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanEnumInterfaces(IntPtr hClientHandle, IntPtr pReserved,
        out IntPtr ppInterfaceList);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanQueryInterface(IntPtr hClientHandle, ref Guid pInterfaceGuid,
        uint wlan_intf_opcode, IntPtr pReserved, out uint pdwDataSize, out IntPtr ppData,
        out uint pWlanOpcodeValueOut);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WlanConnectionParameters
    {
        public int wlanConnectionMode;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? strProfile;
        public IntPtr pDot11Ssid;
        public IntPtr pDesiredBssidList;
        public int dot11BssType;
        public uint dwFlags;
    }

    [DllImport("wlanapi.dll")]
    private static extern uint WlanScan(IntPtr hClientHandle, ref Guid pInterfaceGuid,
        IntPtr pDot11Ssid, IntPtr pIeData, IntPtr pReserved);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanGetAvailableNetworkList(IntPtr hClientHandle, ref Guid pInterfaceGuid,
        uint dwFlags, IntPtr pReserved, out IntPtr ppAvailableNetworkList);

    [DllImport("wlanapi.dll")]
    private static extern uint WlanConnect(IntPtr hClientHandle, ref Guid pInterfaceGuid,
        ref WlanConnectionParameters pConnectionParameters, IntPtr pReserved);

    [DllImport("wlanapi.dll")]
    private static extern void WlanFreeMemory(IntPtr pMemory);
}
