// SPDX-License-Identifier: GPL-3.0-only

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;

using System.Text;
using System.Threading;

internal static partial class AirPlayBackend
{
    // ------------------------------------------------------------------ state
    class State
    {
        public double Pos, Dur;
        public DateTime LastProgress, LastMetaAt, LastAnchorAt, SessionGoneAt;
        public bool HasProgress, HasSessionGone;
        public string Published = "", Song = "", Artist = "", Album = "";
        public double Start, End;
        public DateTime NewTrackUntil; public bool HasNewTrackWindow;
        public bool HasData, AudioOn;
        public bool SawAudio;
        public bool LoggedWaiting;
        public string Status = "Paused";
        public bool TokenSeen;
        public double Rate = 44100.0;
    }

    static readonly State St = new State();

    // ------------------------------------------------------------------ capture (Npcap Packet.dll)
    class Sniffer
    {
        [StructLayout(LayoutKind.Sequential)]
        public struct OVERLAPPED_ENTRY { public IntPtr Internal, InternalHigh, Pointer, hEvent; }
        [StructLayout(LayoutKind.Sequential)]
        public struct PACKET
        {
            public IntPtr hEvent;
            public OVERLAPPED_ENTRY Overlapped;
            public IntPtr Buffer;
            public uint Length;
            public uint BytesReceived;
            public byte IoComplete;
        }

        [DllImport("Packet.dll", CharSet = CharSet.Ansi)]
        static extern bool PacketGetAdapterNames(byte[] names, ref uint size);
        [DllImport("Packet.dll", CharSet = CharSet.Ansi)]
        static extern IntPtr PacketOpenAdapter(string name);
        [DllImport("Packet.dll")] static extern bool PacketCloseAdapter(IntPtr a);
        [DllImport("Packet.dll")] static extern bool PacketSetHwFilter(IntPtr a, uint f);
        [DllImport("Packet.dll")] static extern bool PacketSetBuff(IntPtr a, int size);
        [DllImport("Packet.dll")] static extern bool PacketSetReadTimeout(IntPtr a, int ms);
        [DllImport("Packet.dll")] static extern bool PacketSetMinToCopy(IntPtr a, int n);
        [DllImport("Packet.dll")] static extern IntPtr PacketAllocatePacket();
        [DllImport("Packet.dll")] static extern bool PacketInitPacket(IntPtr p, IntPtr buf, uint len);
        [DllImport("Packet.dll")] static extern bool PacketReceivePacket(IntPtr a, IntPtr p, bool sync);
        [DllImport("Packet.dll")] static extern bool PacketFreePacket(IntPtr p);

        [DllImport("Packet.dll")] static extern IntPtr PacketGetReadEvent(IntPtr adapter);
        [DllImport("Packet.dll")] static extern bool PacketSetBpf(IntPtr adapter, ref BpfProgram program);
        [StructLayout(LayoutKind.Sequential)]
        struct BpfProgram { public uint Length; public IntPtr Instructions; }

        [StructLayout(LayoutKind.Sequential)]
        struct BpfInstruction
        {
            public ushort Code;
            public byte OnTrue, OnFalse;
            public uint Value;
        }

        // Packet.dll accepts classic BPF directly. The offsets here match Feed's Ethernet/IP parser.
        static class CaptureBpf
        {
            const ushort LoadByte = 0x30, LoadHalf = 0x28, LoadWord = 0x20;
            const ushort LoadHeaderLength = 0xb1, LoadHalfIndexed = 0x48, Equal = 0x15, Return = 0x06;

            sealed class ProgramBuilder
            {
                readonly List<BpfInstruction> instructions = new List<BpfInstruction>();
                readonly Dictionary<string,int> labels = new Dictionary<string,int>();
                readonly Dictionary<int,string[]> branches = new Dictionary<int,string[]>();

                public void Mark(string label) { labels.Add(label, instructions.Count); }
                public void Emit(ushort code, uint value) { instructions.Add(new BpfInstruction { Code = code, Value = value }); }

                public void Match(uint value, string onTrue, string onFalse = null)
                {
                    branches.Add(instructions.Count, new[] { onTrue, onFalse });
                    Emit(Equal, value);
                }

                public BpfInstruction[] Build()
                {
                    var program = instructions.ToArray();
                    foreach (var branch in branches) {
                        int index = branch.Key;
                        program[index].OnTrue = Offset(index, branch.Value[0]);
                        program[index].OnFalse = Offset(index, branch.Value[1]);
                    }
                    return program;
                }

                byte Offset(int index, string label)
                {
                    return label == null ? (byte)0 : checked((byte)(labels[label] - index - 1));
                }
            }

            public static BpfInstruction[] Build(int rtsp, int raop, string peer, HashSet<int> audioPorts)
            {
                var b = new ProgramBuilder();
                IPAddress address;
                byte[] peerBytes = IPAddress.TryParse(peer, out address) ? address.GetAddressBytes() : new byte[0];
                b.Emit(LoadHalf, 12);
                b.Match(0x8100, "accept");
                b.Match(0x88a8, "accept");
                b.Match(0x0800, "v4");
                b.Match(0x86dd, "v6", "reject");
                WriteFamily(b, false, rtsp, raop, peerBytes, audioPorts);
                WriteFamily(b, true, rtsp, raop, peerBytes, audioPorts);
                b.Mark("accept");
                b.Emit(Return, 65535);
                b.Mark("reject");
                b.Emit(Return, 0);
                return b.Build();
            }

            static void WriteFamily(ProgramBuilder b, bool ipv6, int rtsp, int raop, byte[] peer, HashSet<int> audioPorts)
            {
                string family = ipv6 ? "v6" : "v4", tcp = family + "tcp", udp = family + "udp";
                ushort loadPort = ipv6 ? LoadHalf : LoadHalfIndexed;
                uint sourcePort = ipv6 ? 54u : 14u;
                b.Mark(family);
                if (!ipv6) b.Emit(LoadHeaderLength, 14);
                b.Emit(LoadByte, ipv6 ? 20u : 23u);
                b.Match(6, tcp);
                b.Match(17, udp, "reject");
                b.Mark(tcp);
                b.Emit(loadPort, sourcePort);
                b.Match((uint)rtsp, "accept");
                if (raop != rtsp) b.Match((uint)raop, "accept");
                b.Emit(loadPort, sourcePort + 2);
                b.Match((uint)rtsp, "accept");
                if (raop != rtsp) b.Match((uint)raop, "accept", "reject");
                else b.Emit(Return, 0);

                b.Mark(udp);
                b.Emit(loadPort, sourcePort);
                b.Match(5353, "accept");
                b.Emit(loadPort, sourcePort + 2);
                b.Match(5353, "accept");
                if (peer.Length == (ipv6 ? 16 : 4)) {
                    for (int i = 0; i < peer.Length; i += 4) {
                        b.Emit(LoadWord, (uint)((ipv6 ? 22 : 26) + i));
                        uint word = ((uint)peer[i] << 24) | ((uint)peer[i+1] << 16) | ((uint)peer[i+2] << 8) | peer[i+3];
                        b.Match(word, null, "reject");
                    }
                    if (audioPorts.Count == 0 || audioPorts.Count > 32) { b.Emit(Return, 65535); return; }
                    b.Emit(loadPort, sourcePort + 2);
                    foreach (int port in audioPorts) b.Match((uint)port, "accept");
                }
                b.Emit(Return, 0);
            }
        }

        class CaptureAdapter
        {
            public IntPtr Adapter, Packet;
            public EventWaitHandle ReadEvent;
            public string Name, LocalIPv4 = "";
            public readonly HashSet<string> LocalAddresses = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            public readonly List<byte> ClientToReceiver = new List<byte>();
            public readonly List<byte> ReceiverToClient = new List<byte>();
            public int ClientCursor, ReceiverCursor;
        }

        readonly List<CaptureAdapter> adapters = new List<CaptureAdapter>();
        readonly HashSet<int> negotiatedAudioPorts = new HashSet<int>();
        string negotiatedAudioPeer = "";
        const int BatchSize = 256 * 1024;
        const int DriverBufferSize = 512 * 1024;
        readonly byte[] batch = new byte[BatchSize];
        readonly AutoResetEvent configurationChanged = new AutoResetEvent(false);
        GCHandle pinnedBatch;
        WaitHandle[] readHandles;
        int firstAdapter;
        string filteredPeer;
        int filteredRtsp, filteredRaop, filteredAudioPorts;
        bool useReadEvents = true;
        public DateTime LastControlAt = DateTime.MinValue;

        public void SignalConfigurationChange() { configurationChanged.Set(); }

        public long Frames, RtspPackets, AudioPkts;
        public volatile int RtspPort = 7000;
        public volatile int RaopPort = 7000;
        public readonly List<string> LocalIPv4s = new List<string>();
        public volatile bool ConnClosed;
        public volatile string PeerMac = "";
        public volatile string PeerV6 = "";
        public volatile string PeerV4 = "";
        public volatile string ActivePeer = "";
        public string DeviceName { get; private set; } = "";
        int senderControlPort, receiverControlPort;

        static readonly byte[][] Markers = new byte[][] {
            Encoding.ASCII.GetBytes("OPTIONS "), Encoding.ASCII.GetBytes("SET_PARAMETER "),
            Encoding.ASCII.GetBytes("TEARDOWN "), Encoding.ASCII.GetBytes("FLUSH "),
            Encoding.ASCII.GetBytes("ANNOUNCE "), Encoding.ASCII.GetBytes("SETUP "),
            Encoding.ASCII.GetBytes("RECORD "), Encoding.ASCII.GetBytes("GET_PARAMETER "),
            Encoding.ASCII.GetBytes("POST "), Encoding.ASCII.GetBytes("GET ")
        };

        public string Open()
        {
            var buf = new byte[65536]; uint sz = 65536;
            if (!PacketGetAdapterNames(buf, ref sz)) return "adapter list failed";
            var text = Encoding.ASCII.GetString(buf, 0, (int)sz);
            var parts = text.Split('\0');
            int blank = Array.IndexOf(parts, "");
            if (blank < 0) blank = parts.Length;
            int opened = 0;
            pinnedBatch = GCHandle.Alloc(batch, GCHandleType.Pinned);
            // Scale the blocking read timeout by adapter count to reduce empty reads
            // while keeping a complete idle sweep within roughly 1.2 seconds.
            int readTimeoutMs = Math.Max(1, Math.Min(75, 1200 / Math.Max(1, blank)));
            var failures = new List<string>();
            for (int i = 0; i < blank; i++)
            {
                string name = parts[i];
                if (string.IsNullOrEmpty(name)) continue;
                var capture = new CaptureAdapter();
                capture.Name = name;
                // Packet.dll names adapters as \\Device\\NPF_{GUID}; use the GUID to find
                // each interface's addresses for interface-bound mDNS and local announcements.
                int guidStart = name.IndexOf('{'), guidEnd = name.IndexOf('}', guidStart + 1);
                if (guidStart >= 0 && guidEnd > guidStart)
                {
                    string adapterId = name.Substring(guidStart + 1, guidEnd - guidStart - 1);
                    try
                    {
                        foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                        {
                            if (!ni.Id.Trim('{', '}').Equals(adapterId, StringComparison.OrdinalIgnoreCase)) continue;
                            foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                            {
                                string address = ua.Address.ToString().Split('%')[0];
                                capture.LocalAddresses.Add(NormalizeAddress(address));
                                if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                                if (capture.LocalIPv4.Length == 0) capture.LocalIPv4 = address;
                                byte[] bytes = ua.Address.GetAddressBytes();
                                bool apipa = bytes.Length == 4 && bytes[0] == 169 && bytes[1] == 254;
                                if (!apipa && !IPAddress.IsLoopback(ua.Address) && !LocalIPv4s.Contains(address)) LocalIPv4s.Add(address);
                            }
                            break;
                        }
                    }
                    catch { }
                }

                capture.Adapter = PacketOpenAdapter(name);
                if (capture.Adapter == IntPtr.Zero || capture.Adapter == (IntPtr)(-1))
                { failures.Add(name + " (open failed)"); continue; }
                PacketSetHwFilter(capture.Adapter, 0x000F);
                PacketSetBuff(capture.Adapter, DriverBufferSize);
                PacketSetMinToCopy(capture.Adapter, 0);
                capture.Packet = PacketAllocatePacket();
                if (capture.Packet == IntPtr.Zero ||
                    !PacketInitPacket(capture.Packet, pinnedBatch.AddrOfPinnedObject(), BatchSize))
                {
                    CloseAdapter(capture);
                    failures.Add(name + " (packet buffer failed)");
                    continue;
                }
                try {
                    var readEvent = PacketGetReadEvent(capture.Adapter);
                    if (readEvent != IntPtr.Zero && readEvent != new IntPtr(-1)) {
                        capture.ReadEvent = new EventWaitHandle(false, EventResetMode.ManualReset);
                        capture.ReadEvent.SafeWaitHandle = new Microsoft.Win32.SafeHandles.SafeWaitHandle(readEvent, false);
                    }
                } catch (EntryPointNotFoundException) { }
                useReadEvents &= capture.ReadEvent != null;
                adapters.Add(capture);
                opened++;
            }
            if (opened == 0) { Close(); return "no Npcap adapters could be opened"; }
            var handles = new List<WaitHandle> { configurationChanged };
            if (stopEvent != null) handles.Add(stopEvent);
            firstAdapter = handles.Count;
            useReadEvents &= handles.Count + adapters.Count <= 64;
            foreach (var capture in adapters) {
                PacketSetReadTimeout(capture.Adapter, useReadEvents ? -1 : readTimeoutMs);
                if (useReadEvents) handles.Add(capture.ReadEvent);
            }
            readHandles = handles.ToArray();
            UpdateCaptureFilter();
            Log("capture wait: " + (useReadEvents ? "adapter events" : "blocking reads"));
            return "OK: capturing " + opened + " Npcap adapter(s)" +
                (failures.Count > 0 ? "; skipped " + failures.Count : "");
        }

        static void CloseAdapter(CaptureAdapter capture)
        {
            try { if (capture.Packet != IntPtr.Zero) PacketFreePacket(capture.Packet); } catch { }
            if (capture.ReadEvent != null) capture.ReadEvent.Dispose();
            try { if (capture.Adapter != IntPtr.Zero) PacketCloseAdapter(capture.Adapter); } catch { }
            capture.Adapter = capture.Packet = IntPtr.Zero;
        }

        public void Close()
        {
            foreach (var capture in adapters) CloseAdapter(capture);
            adapters.Clear();
            if (pinnedBatch.IsAllocated) pinnedBatch.Free();
        }

        static string NormalizeAddress(string address)
        {
            try { return BitConverter.ToString(IPAddress.Parse(address.Split('%')[0]).GetAddressBytes()).Replace("-", ""); }
            catch { return address.Split('%')[0]; }
        }

        static ushort U16(byte[] b, int o) { return (ushort)((b[o] << 8) | b[o + 1]); }
        static uint U32(byte[] b, int o) { return (uint)((b[o] << 24) | (b[o + 1] << 16) | (b[o + 2] << 8) | b[o + 3]); }

        void UpdateCaptureFilter()
        {
            int rtsp = RtspPort, raop = RaopPort;
            string peer = ActivePeer;
            int portCount = negotiatedAudioPorts.Count;
            if (rtsp == filteredRtsp && raop == filteredRaop && peer == filteredPeer && portCount == filteredAudioPorts) return;
            filteredRtsp = rtsp;
            filteredRaop = raop;
            filteredPeer = peer;
            filteredAudioPorts = portCount;
            try {
                var instructions = CaptureBpf.Build(rtsp, raop, peer, negotiatedAudioPorts);
                var pinned = GCHandle.Alloc(instructions, GCHandleType.Pinned);
                try {
                    var program = new BpfProgram { Length = (uint)instructions.Length, Instructions = pinned.AddrOfPinnedObject() };
                    int installed = 0;
                    foreach (var capture in adapters)
                        if (PacketSetBpf(capture.Adapter, ref program)) installed++;
                    if (installed != adapters.Count || Verbose || string.IsNullOrEmpty(peer))
                        Log("capture filter installed on " + installed + "/" + adapters.Count + " adapters");
                } finally { pinned.Free(); }
            } catch (Exception e) { Log("capture filter: " + e.Message); }
        }


        public List<string> Pump(int timeoutMs)
        {
            UpdateCaptureFilter();
            var events = new List<string>();
            if (!useReadEvents) {
                foreach (var capture in adapters) ReadBatch(capture, events);
                return events;
            }
            int ready = WaitHandle.WaitAny(readHandles, timeoutMs);
            if (ready >= firstAdapter && ready < readHandles.Length) {
                ReadBatch(adapters[ready - firstAdapter], events);
                for (int i = 0; i < adapters.Count; i++)
                    if (i != ready - firstAdapter && adapters[i].ReadEvent.WaitOne(0))
                        ReadBatch(adapters[i], events);
            }
            return events;
        }

        void ReadBatch(CaptureAdapter capture, List<string> events)
        {
            if (!PacketReceivePacket(capture.Adapter, capture.Packet, true)) return;
            var packet = (PACKET)Marshal.PtrToStructure(capture.Packet, typeof(PACKET));
            uint n = packet.BytesReceived;
            for (int off = 0; off + 20 <= n;) {
                int caplen = batch[off + 8] | (batch[off + 9] << 8) | (batch[off + 10] << 16) | (batch[off + 11] << 24);
                if (caplen <= 0 || caplen > 65535 || off + 20 + caplen > n) break;
                Frames++;
                Feed(capture, batch, off + 20, caplen, events);
                off += ((20 + caplen) + 3) & ~3;
            }
        }

        public void ResetSession()
        {
            ActivePeer = PeerV4 = PeerV6 = negotiatedAudioPeer = "";
            DeviceName = "";
            senderControlPort = receiverControlPort = 0;
            ConnClosed = false;
            negotiatedAudioPorts.Clear();
            LastControlAt = DateTime.MinValue;
            foreach (var capture in adapters) {
                capture.ClientToReceiver.Clear();
                capture.ReceiverToClient.Clear();
                capture.ClientToReceiver.TrimExcess();
                capture.ReceiverToClient.TrimExcess();
                capture.ClientCursor = capture.ReceiverCursor = 0;
            }
        }


        void Feed(CaptureAdapter capture, byte[] f, int baseOff, int len, List<string> events)
        {
            if (len < 34) return;
            int etherType = U16(f, baseOff + 12);
            int off = baseOff + 14;
            while ((etherType == 0x8100 || etherType == 0x88A8) && off + 4 <= baseOff + len)
            { etherType = U16(f, off + 2); off += 4; }

            if (etherType == 0x0800)
            {
                if (off + 20 > baseOff + len) return;
                int ihl = (f[off] & 0x0f) * 4;
                if (ihl < 20) return;
                int proto = f[off + 9];
                int tot = U16(f, off + 2);
                string src = f[off + 12] + "." + f[off + 13] + "." + f[off + 14] + "." + f[off + 15];
                string dst = f[off + 16] + "." + f[off + 17] + "." + f[off + 18] + "." + f[off + 19];
                int l4 = off + ihl;
                int payloadLen = tot - ihl;
                HandleL4(capture, f, baseOff, len, l4, proto, payloadLen, src, dst, false, events);
            }
            else if (etherType == 0x86DD)
            {
                if (off + 40 > baseOff + len) return;
                int proto = f[off + 6];
                int payloadLen = U16(f, off + 4);
                var sb = new StringBuilder();
                for (int i = 0; i < 16; i += 2) { if (i > 0) sb.Append(':'); sb.Append(f[off + 8 + i].ToString("x2")).Append(f[off + 9 + i].ToString("x2")); }
                string src = sb.ToString();
                sb.Length = 0;
                for (int i = 0; i < 16; i += 2) { if (i > 0) sb.Append(':'); sb.Append(f[off + 24 + i].ToString("x2")).Append(f[off + 25 + i].ToString("x2")); }
                string dst = sb.ToString();
                HandleL4(capture, f, baseOff, len, off + 40, proto, payloadLen, src, dst, true, events);
            }
        }

        void HandleL4(CaptureAdapter capture, byte[] f, int baseOff, int len, int l4, int proto, int payloadLen, string src, string dst, bool v6, List<string> events)
        {
            if (proto == 17)   // UDP: large packets from the active AirPlay peer to a local address
            {
                if (l4 + 8 > baseOff + len) return;
                int sp = U16(f, l4), dp = U16(f, l4 + 2);
                int payload = payloadLen - 8;
                if ((sp == 5353 || dp == 5353) && capture.LocalIPv4.Length > 0 && src == capture.LocalIPv4 && payload > 12 && l4 + 8 + payload <= baseOff + len)
                {
                    var mdns = new byte[payload];
                    Array.Copy(f, l4 + 8, mdns, 0, payload);
                    Dacp.ObserveAirPlayMdns(mdns);
                }
                string normalizedSrc = NormalizeAddress(src);
                bool AirPlayPeer = (!string.IsNullOrEmpty(PeerV4) && normalizedSrc == NormalizeAddress(PeerV4)) ||
                                   (!string.IsNullOrEmpty(PeerV6) && normalizedSrc == NormalizeAddress(PeerV6));
                bool ToThisComputer = capture.LocalAddresses.Contains(NormalizeAddress(dst));
                if (AirPlayPeer && ToThisComputer && payload >= 500 && IsAudioPort(dp)) AudioPkts++;
                return;
            }
            if (proto != 6) return;
            if (l4 + 20 > baseOff + len) return;
            int sport = U16(f, l4), dport = U16(f, l4 + 2);
            int doff = (f[l4 + 12] >> 4) * 4;
            int flags = f[l4 + 13];
            int rtspPort = RtspPort, raopPort = RaopPort;
            if (senderControlPort != 0 && (flags & 0x05) != 0 &&
                ((sport == senderControlPort && dport == receiverControlPort && src == ActivePeer) ||
                 (sport == receiverControlPort && dport == senderControlPort && dst == ActivePeer))) ConnClosed = true;
            int payOff = l4 + doff;
            int payLen = (baseOff + len) - payOff;
            if (payLen <= 0) return;
            if (dport == rtspPort || dport == raopPort)
            {
                RtspPackets++;
                if (len >= 12)
                {
                    var sb = new StringBuilder(17);
                    for (int k = 6; k < 12; k++) { if (k > 6) sb.Append('-'); sb.Append(f[baseOff + k].ToString("X2")); }
                    PeerMac = sb.ToString();
                }
                string peer = NormalizeAddress(src);
                ActivePeer = src;
                LastControlAt = DateTime.UtcNow;
                if (negotiatedAudioPeer != peer)
                {
                    DeviceName = "";
                    senderControlPort = receiverControlPort = 0;
                    negotiatedAudioPorts.Clear();
                    negotiatedAudioPeer = peer;
                }
                if (v6) PeerV6 = src; else PeerV4 = src;
                Append(capture.ClientToReceiver, ref capture.ClientCursor, f, payOff, payLen);
                int firstEvent = events.Count;
                Parse(capture.ClientToReceiver, ref capture.ClientCursor, events);
                for (int i = firstEvent; i < events.Count; i++) {
                    if (!events[i].Split('\n').Any(item => item.StartsWith("P|", StringComparison.Ordinal) ||
                        item.StartsWith("M|", StringComparison.Ordinal))) continue;
                    senderControlPort = sport;
                    receiverControlPort = dport;
                    ConnClosed = false;
                    break;
                }
            }
            else if (sport == rtspPort || sport == raopPort)
            {
                RtspPackets++;
                if (v6) PeerV6 = dst; else PeerV4 = dst;
                Append(capture.ReceiverToClient, ref capture.ReceiverCursor, f, payOff, payLen);
                DiscoverAudioPorts(capture);
            }
        }

        bool IsAudioPort(int port)
        {
            // Once SETUP gives us the receiver's media port, use that exact port.
            // Keep the peer-scoped packet-size fallback only until negotiation is visible.
            return negotiatedAudioPorts.Count == 0 || negotiatedAudioPorts.Contains(port);
        }

        void DiscoverAudioPorts(CaptureAdapter capture)
        {
            var data = capture.ReceiverToClient;
            if (data.Count == 0) return;
            int start = Math.Max(0, data.Count - 8192);
            string text = Encoding.ASCII.GetString(data.ToArray(), start, data.Count - start);
            var patterns = new[] {
                @"(?:server_port|audio[_-]?port|dataPort)\s*[=:]\s*[""']?(\d+)",
                @"<key>\s*dataPort\s*</key>\s*<integer>\s*(\d+)\s*</integer>"
            };
            foreach (var pattern in patterns)
            {
                var matches = System.Text.RegularExpressions.Regex.Matches(text, pattern,
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                foreach (System.Text.RegularExpressions.Match match in matches)
                {
                    for (int g = 1; g <= Math.Min(1, match.Groups.Count - 1); g++)
                    {
                        int port;
                        if (!int.TryParse(match.Groups[g].Value, out port) || port <= 0 || port > 65535) continue;
                        if (negotiatedAudioPorts.Add(port)) Log("audio UDP port discovered from RTSP SETUP: " + port);
                    }
                }
            }
            // Keep only a short tail so split headers still match without retaining an
            // unbounded copy of the receiver-to-sender control stream.
            if (data.Count > 8192) data.RemoveRange(0, data.Count - 8192);
            capture.ReceiverCursor = 0;
        }

        static void Append(List<byte> dst, ref int cursor, byte[] src, int off, int len)
        {
            if (cursor > 65536) { dst.RemoveRange(0, cursor); cursor = 0; }
            for (int i = 0; i < len; i++) dst.Add(src[off + i]);
        }

        void Parse(List<byte> buf, ref int cursor, List<string> events)
        {
            while (true)
            {
                int best = -1; int bestMarker = -1;
                for (int i = cursor; i < buf.Count; i++)
                {
                    for (int m = 0; m < Markers.Length; m++)
                    {
                        var mk = Markers[m];
                        if (i + mk.Length > buf.Count) continue;
                        bool ok = true;
                        for (int k = 0; k < mk.Length; k++) if (buf[i + k] != mk[k]) { ok = false; break; }
                        if (ok) { best = i; bestMarker = m; break; }
                    }
                    if (best >= 0) break;
                }
                if (best < 0)
                {
                    // keep a tail in case a message straddles packets
                    if (cursor > 0 && buf.Count - cursor < 8192) break;
                    if (buf.Count > 8192) { buf.RemoveRange(0, buf.Count - 8192); cursor = 0; }
                    break;
                }
                if (best > cursor) cursor = best;
                int headEnd = -1;
                for (int i = cursor; i + 3 < buf.Count; i++)
                    if (buf[i] == 13 && buf[i + 1] == 10 && buf[i + 2] == 13 && buf[i + 3] == 10) { headEnd = i; break; }
                if (headEnd < 0) break;                       // headers not complete yet
                var packet = buf.ToArray();
                string head = Encoding.UTF8.GetString(packet, cursor, headEnd - cursor);
                int contentLength = 0;
                foreach (var line in head.Split(new[] { "\r\n" }, StringSplitOptions.None))
                {
                    int c = line.IndexOf(':');
                    if (c <= 0) continue;
                    if (line.Substring(0, c).Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                        int.TryParse(line.Substring(c + 1).Trim(), out contentLength);
                }
                int bodyStart = headEnd + 4;
                if (contentLength < 0) contentLength = 0;
                if (contentLength > buf.Count - bodyStart) break;   // body not complete yet
                string clientName = Field(head, "X-Apple-Client-Name");
                if (clientName.Length == 0 && head.StartsWith("SETUP ", StringComparison.Ordinal))
                    clientName = AirPlayDeviceName.FromSetup(packet, bodyStart, contentLength);
                if (clientName.Length > 0) DeviceName = clientName;
                string ev = Handle(packet, bodyStart, contentLength, head);
                if (ev != null && ev.Length > 0) events.Add(ev);
                cursor = bodyStart + contentLength;
                if (cursor > 65536) { buf.RemoveRange(0, cursor); cursor = 0; }
            }
        }

        static string Field(string head, string name)
        {
            foreach (var line in head.Split(new[] { "\r\n" }, StringSplitOptions.None))
            {
                int c = line.IndexOf(':');
                if (c <= 0) continue;
                if (line.Substring(0, c).Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                    return line.Substring(c + 1).Trim();
            }
            return "";
        }

        static string Handle(byte[] arr, int cs, int cl, string head)
        {
            string ct = Field(head, "Content-Type");
            var o = new StringBuilder();
            // DACP credentials ride on every request (incl. OPTIONS keepalives)
            string dacpId = Field(head, "DACP-ID"), activeR = Field(head, "Active-Remote");
            if (dacpId.Length > 0) o.Append("D|").Append(dacpId).Append('|').Append(activeR).Append('\n');
            if (ct.StartsWith("text/parameters"))
            {
                string body = Encoding.ASCII.GetString(arr, cs, cl);
                int pi = body.IndexOf("progress:");
                if (pi >= 0) o.Append("P|").Append(body.Substring(pi + 9).Trim()).Append('\n');
            }
            else if (ct.StartsWith("application/x-dmap-tagged"))
            {
                string minm = DmapField(arr, cs, cl, "minm");
                string asar = DmapField(arr, cs, cl, "asar");
                string asal = DmapField(arr, cs, cl, "asal");
                if (minm.Length == 0 && asar.Length == 0 && asal.Length == 0) return o.ToString();
                o.Append("M|").Append(Clean(minm)).Append('|').Append(Clean(asar)).Append('|').Append(Clean(asal)).Append('\n');
            }
            else if (ct.StartsWith("image/jpeg"))
            {
                try
                {
                    Directory.CreateDirectory(Work);
                    var body = new byte[cl];
                    Array.Copy(arr, cs, body, 0, cl);
                    File.WriteAllBytes(ArtFile, body);
                    o.Append("A|artwork.jpg|").Append(cl).Append('\n');
                }
                catch (Exception ex) { Log("artwork write failed: " + ex.Message); }
            }
            else if (ct.Length == 0 && head.StartsWith("OPTIONS")) o.Append("K|\n");
            else if (ct.Length == 0 && head.StartsWith("TEARDOWN")) o.Append("T|\n");
            return o.ToString();
        }

        static string Clean(string s) { return s.Replace("|", "/").Replace("\n", " ").Replace("\r", " "); }

        static string DmapField(byte[] b, int start, int len, string key)
        {
            var kb = Encoding.ASCII.GetBytes(key);
            int end = start + len;
            for (int i = start; i + 8 <= end; i++)
            {
                if (b[i] != kb[0] || b[i + 1] != kb[1] || b[i + 2] != kb[2] || b[i + 3] != kb[3]) continue;
                long ln = U32(b, i + 4);
                if (ln <= 0 || ln > 4096 || i + 8 + ln > end) continue;
                return Encoding.UTF8.GetString(b, i + 8, (int)ln).Trim();
            }
            return "";
        }
    }

    // ------------------------------------------------------------------ metadata rules
    // asar = "song — artist" | minm = "lyric - song/artist" | minm = "song - artist" (window) |
    // minm = "song" (lyrics off, iOS sends a clean title) | asar = "artist1/artist2" (never split)
    static readonly System.Text.RegularExpressions.Regex DashRe =
        new System.Text.RegularExpressions.Regex(@"^(.+?)\s+[-–—]\s+(.+)$");

    class Meta { public string Song = "", Artist = "", Album = "", Source = "fallback"; }

    static Meta ResolveMeta(string minm, string asar, string asal, string fallback, bool inWindow)
    {
        var m = new Meta();
        m.Song = fallback; m.Artist = asar; m.Album = asal;
        var dash = new System.Text.RegularExpressions.Regex(@"\s+[-–—]\s+");
        if (!string.IsNullOrEmpty(asar) && dash.IsMatch(asar))
        {
            var g = dash.Split(asar, 2);
            m.Song = g[0].Trim(); m.Artist = g[1].Trim(); m.Source = "asar"; return m;
        }
        if (!string.IsNullOrEmpty(minm))
        {
            var mm = System.Text.RegularExpressions.Regex.Match(minm, @"^(.+?)\s+[-–—]\s+([^/]+)/(.+)$");
            if (mm.Success) { m.Song = mm.Groups[2].Value.Trim(); m.Artist = mm.Groups[3].Value.Trim(); m.Source = "minm-slash"; return m; }
            if (inWindow)
            {
                var md = DashRe.Match(minm);
                if (md.Success) { m.Song = md.Groups[1].Value.Trim(); m.Artist = md.Groups[2].Value.Trim(); m.Source = "minm-dash"; return m; }
                if (minm.Trim().Length > 0) { m.Song = minm.Trim(); m.Source = "first"; return m; }
            }
            // lyrics OFF: "song - artist" outside the window is safe when the right side IS the artist
            if (!string.IsNullOrEmpty(asar) && !dash.IsMatch(asar))
            {
                var md2 = DashRe.Match(minm);
                if (md2.Success)
                {
                    string right = md2.Groups[2].Value.Trim(); string art = asar.Trim();
                    if (right == art || right.StartsWith(art))
                    { m.Song = md2.Groups[1].Value.Trim(); m.Artist = art; m.Source = "minm-dash-anchored"; return m; }
                }
            }
        }
        return m;
    }

    // ------------------------------------------------------------------ DACP reverse control
    static class Dacp
    {
        public static bool Enabled {
            get {
                try { return !stopEvent.WaitOne(0) && controlEnabled.WaitOne(0); }
                catch (ObjectDisposedException) { return false; }
            }
        }
        public static volatile string Token = "";
        public static volatile string Host = "";
        public static volatile int Port = 0;
        static string endpointPeer = "", senderHost = "";
        public static int Sent, SmtcEvents;
        public static string LastLog = "";
        static readonly object SendLock = new object();
        static string LastSuccessfulCommand = "", LastSuccessfulSource = "";
        static DateTime LastSuccessfulAt = DateTime.MinValue;

        public static string Send(string cmd, string src, string expectedToken, string expectedPeer)
        {
            string msg = SendCore(cmd, src, expectedToken, expectedPeer, false, out _);
            if (!string.IsNullOrEmpty(msg)) { LastLog = msg; Log("control: " + msg); }   // log both paths, not just the last writer
            return msg;
        }

        public static void ScanOnce(string cmd, string token, string peer)
        {
            lock (SendLock) {
                bool wasPlaying = St.Status == "Playing";
                string started = SendCore(cmd, "smtc", token, peer, false, out bool accepted);
                if (started.Length != 0) Log("control: " + started);
                if (!accepted) return;
                try {
                    stopEvent.WaitOne(800);
                } finally {
                    string ended = SendCore(wasPlaying ? "playresume" : "pause", "smtc", token, peer, true, out _);
                    if (ended.Length != 0) Log("control: " + ended);
                }
            }
        }

        static string SendCore(string cmd, string src, string expectedToken, string expectedPeer,
            bool endScan, out bool accepted)
        {
            accepted = false;
            if (cmd == null) { LastLog = Stamp() + " unmapped button"; return LastLog; }
            lock (SendLock)
            {
                if (!endScan && !Enabled) return "";
                string tok, host;
                int port;
                lock (EndpointLock) {
                    tok = Token; host = Host; port = Port;
                    if (tok != expectedToken || endpointPeer != expectedPeer || SnifferRef.ActivePeer != expectedPeer) return "";
                }
                if (string.IsNullOrEmpty(tok) || string.IsNullOrEmpty(host) || port == 0)
                    return Stamp() + " [" + src + "] " + cmd + " skipped (no Active-Remote/host/port)";
                if (cmd == LastSuccessfulCommand && src != LastSuccessfulSource &&
                    (DateTime.UtcNow - LastSuccessfulAt).TotalMilliseconds < 250)
                {
                    LastLog = Stamp() + " [" + src + "] " + cmd + " deduplicated (same action from " + LastSuccessfulSource + ")";
                    return LastLog;
                }
                try
                {
                    IPAddress addr;
                    if (!IPAddress.TryParse(host, out addr))
                    { LastLog = Stamp() + " " + cmd + " bad host '" + host + "'"; return ""; }
                    using (var c = new TcpClient(addr.AddressFamily))
                    {
                        var ar = c.BeginConnect(addr, port, null, null);
                        if (!ar.AsyncWaitHandle.WaitOne(1500)) { LastLog = Stamp() + " " + cmd + " connect timeout"; return ""; }
                        c.EndConnect(ar);
                        string req = "GET /ctrl-int/1/" + cmd + " HTTP/1.1\r\nHost: " + host + ":" + port +
                                     "\r\nActive-Remote: " + tok + "\r\n\r\n";
                        var bytes = Encoding.ASCII.GetBytes(req);
                        var st = c.GetStream();
                        st.Write(bytes, 0, bytes.Length); st.Flush();
                        var buf = new byte[256]; int n = 0;
                        try { st.ReadTimeout = 1500; n = st.Read(buf, 0, 256); } catch { }
                        string status = n > 0 ? Encoding.ASCII.GetString(buf, 0, n).Split('\r')[0].Trim() : "(no response)";
                        Sent++;
                        int statusCode;
                        var statusParts = status.Split(' ');
                        accepted = status.StartsWith("HTTP/", StringComparison.Ordinal) && statusParts.Length > 1 &&
                            int.TryParse(statusParts[1], out statusCode) && statusCode >= 200 && statusCode < 300;
                        if (accepted)
                        {
                            LastSuccessfulCommand = cmd;
                            LastSuccessfulSource = src;
                            LastSuccessfulAt = DateTime.UtcNow;
                        }
                        if (accepted) {
                            if (cmd == "play" || cmd == "playresume") St.Status = "Playing";
                            else if (cmd == "pause" || cmd == "stop") St.Status = "Paused";
                            else if (cmd == "playpause") St.Status = (St.Status == "Playing") ? "Paused" : "Playing";
                        }
                        LastLog = Stamp() + " [" + src + "] -> " + cmd + " : " + status;
                    }
                }
                catch (Exception ex) { LastLog = Stamp() + " [" + src + "] -> " + cmd + " EXC " + ex.Message; }
                return LastLog;
            }
        }
        static string Stamp() { return DateTime.Now.ToString("HH:mm:ss"); }

        // ---- mDNS: multicast query, then unicast to candidates we already know
        public static string Resolve(string activePeer, string token, int timeoutMs)
        {
            try
            {
                var q = BuildQuery("_dacp._tcp.local");
                var want = new[] { "_dacp._tcp.local" };
                var candidates = new List<IPAddress>();
                int port = 0; string ip = "";
                // Prefer the endpoint of the active RTSP peer. Multicast answers may contain
                // several DACP services when multiple adapters or receivers are present.

                string activeEndpoint;
                if (!string.IsNullOrEmpty(activePeer) && TryResolvePeer(activePeer, token, q, timeoutMs, out activeEndpoint))
                    return activeEndpoint;
                // 1) multicast (v4 + v6)
                foreach (var target in new[] { new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353), new IPEndPoint(IPAddress.Parse("ff02::fb"), 5353) })
                {
                    try
                    {
                        using (var u = new UdpClient(target.AddressFamily))
                        {
                            u.Client.ReceiveTimeout = 900;
                            u.Send(q, q.Length, target);
                            var end = DateTime.UtcNow.AddMilliseconds(timeoutMs / 2);
                            while (DateTime.UtcNow < end)
                            {
                                IPEndPoint ep = null;
                                byte[] r;
                                try { r = u.Receive(ref ep); } catch { break; }
                                ParseMdns(r, ref port, ref ip, candidates, "_dacp._tcp.local");
                            }
                        }
                    }
                    catch { }
                }
                // 2) unicast to anything we learned (or the peer address the sniffer saw)
                foreach (var cand in CandidateList(candidates))
                {
                    if (port != 0) break;
                    try
                    {
                        using (var u = new UdpClient(cand.AddressFamily))
                        {
                            u.Client.ReceiveTimeout = 900;
                            u.Send(q, q.Length, new IPEndPoint(cand, 5353));
                            var end = DateTime.UtcNow.AddMilliseconds(1200);
                            while (DateTime.UtcNow < end)
                            {
                                IPEndPoint ep = null; byte[] r;
                                try { r = u.Receive(ref ep); } catch { break; }
                                ParseMdns(r, ref port, ref ip, candidates, "_dacp._tcp.local");
                            }
                        }
                    }
                    catch { }
                }
                if (port != 0)
                {
                    return SetEndpoint(activePeer, token, port, "");
                }
                return "";
            }
            catch (Exception ex) { return "EXC " + ex.Message; }
        }

        static readonly object EndpointLock = new object();

        public static void SetToken(string token)
        {
            lock (EndpointLock) {
                if (Token == token) return;
                Token = token;
                Host = "";
                Port = 0;
                endpointPeer = senderHost = "";
            }
        }

        public static string DeviceNameFor(string peer)
        {
            lock (EndpointLock) return peer == endpointPeer ? senderHost : "";
        }

        static string SetEndpoint(string peer, string token, int port, string serviceHost)
        {
            lock (EndpointLock) {
                if (string.IsNullOrEmpty(token) || Token != token || SnifferRef.ActivePeer != peer) return "";
                if (endpointPeer != peer) senderHost = "";
                endpointPeer = peer;
                const string local = ".local";
                if (serviceHost.EndsWith(local, StringComparison.OrdinalIgnoreCase)) {
                    string label = serviceHost.Substring(0, serviceHost.Length - local.Length);
                    Guid identifier;
                    if (label.Length > 0 && label.IndexOf('.') < 0 && !Guid.TryParse(label, out identifier)) {
                        try { senderHost = new System.Globalization.IdnMapping().GetUnicode(label); }
                        catch (ArgumentException) { senderHost = label; }
                    }
                }
                Host = Scopeify(peer);
                Port = port;
                return Host + ":" + Port;
            }
        }

        static bool TryResolvePeer(string peer, string token, byte[] query, int timeoutMs, out string endpoint)
        {
            endpoint = "";
            IPAddress address;
            if (!IPAddress.TryParse(Scopeify(peer), out address)) return false;
            try
            {
                using (var u = new UdpClient(address.AddressFamily))
                {
                    u.Client.ReceiveTimeout = Math.Max(250, Math.Min(900, timeoutMs));
                    u.Send(query, query.Length, new IPEndPoint(address, 5353));
                    var end = DateTime.UtcNow.AddMilliseconds(Math.Max(500, Math.Min(1200, timeoutMs)));
                    while (DateTime.UtcNow < end)
                    {
                        IPEndPoint ep = null;
                        byte[] response;
                        try { response = u.Receive(ref ep); }
                        catch (SocketException) { break; }
                        int port = 0; string host = "";
                        string target = ParseMdns(response, ref port, ref host, new List<IPAddress>(), "_dacp._tcp.local");
                        if (port == 0) continue;
                        if (ep == null || !ep.Address.GetAddressBytes().SequenceEqual(address.GetAddressBytes())) continue;
                        endpoint = SetEndpoint(peer, token, port, target);
                        return !string.IsNullOrEmpty(endpoint);
                    }
                }
            }
            catch { }
            return false;
        }

        /// <summary>IPv6 link-local targets need a scope id ("%12") or the connect fails.</summary>
        static string Scopeify(string host)
        {
            if (host.IndexOf(':') < 0) return host;            // IPv4
            if (host.IndexOf('%') >= 0) return host;           // already scoped
            if (!host.StartsWith("fe80", StringComparison.OrdinalIgnoreCase)) return host;
            int idx = WifiIndex();
            return idx > 0 ? host + "%" + idx : host;
        }

        static int WifiIndex()
        {
            try
            {
                foreach (var ni in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.NetworkInterfaceType != System.Net.NetworkInformation.NetworkInterfaceType.Wireless80211) continue;
                    if (ni.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up) continue;
                    var props = ni.GetIPProperties();
                    if (props == null) continue;
                    var v4 = props.GetIPv4Properties();
                    if (v4 != null) return v4.Index;
                }
            }
            catch { }
            return 0;
        }

        static IEnumerable<IPAddress> CandidateList(List<IPAddress> seen)        {
            var list = new List<IPAddress>();
            var active = SnifferRef != null ? SnifferRef.ActivePeer : "";
            if (!string.IsNullOrEmpty(active)) { try { var a = IPAddress.Parse(active); if (!list.Contains(a)) list.Add(a); } catch { } }
            foreach (var a in seen) if (!list.Contains(a)) list.Add(a);
            var v6 = SnifferRef != null ? SnifferRef.PeerV6 : "";
            var v4 = SnifferRef != null ? SnifferRef.PeerV4 : "";
            if (!string.IsNullOrEmpty(v4)) { try { var a = IPAddress.Parse(v4); if (!list.Contains(a)) list.Add(a); } catch { } }
            if (!string.IsNullOrEmpty(v6)) { try { var a = IPAddress.Parse(v6); if (!list.Contains(a)) list.Add(a); } catch { } }
            return list;
        }

        static byte[] BuildQuery(string service)
        {
            var ms = new MemoryStream();
            var w = new BinaryWriter(ms);
            w.Write(new byte[] { 0x12, 0x35, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00 });
            foreach (var part in service.Split('.'))
            { w.Write((byte)part.Length); w.Write(Encoding.ASCII.GetBytes(part)); }
            w.Write((byte)0); w.Write((byte)0); w.Write((byte)12); w.Write((byte)0); w.Write((byte)1);
            return ms.ToArray();
        }

        static string ReadName(byte[] d, ref int off)
        {
            var labels = new List<string>();
            int pos = off, next = -1, guard = 0;
            while (pos < d.Length && guard++ < 128)
            {
                int len = d[pos++];
                if (len == 0) { if (next < 0) next = pos; break; }
                if ((len & 0xC0) == 0xC0)
                {
                    if (pos >= d.Length) break;
                    int target = ((len & 0x3F) << 8) | d[pos++];
                    if (next < 0) next = pos;
                    if (target >= d.Length) break;
                    pos = target;
                    continue;
                }
                if (pos + len > d.Length) break;
                labels.Add(Encoding.ASCII.GetString(d, pos, len));
                pos += len;
            }
            off = next >= 0 ? next : pos;
            return string.Join(".", labels.ToArray());
        }

        static string ParseMdns(byte[] d, ref int port, ref string ip, List<IPAddress> candidates, string wantedService)
        {
            string serviceTarget = "";
            if (d == null || d.Length < 12) return serviceTarget;
            int off = 12;
            int qd = (d[4] << 8) | d[5], an = (d[6] << 8) | d[7], ns = (d[8] << 8) | d[9], ar = (d[10] << 8) | d[11];
            for (int i = 0; i < qd && off < d.Length; i++) { ReadName(d, ref off); off += 4; }
            for (int i = 0; i < an + ns + ar && off + 10 <= d.Length; i++)
            {
                string owner = ReadName(d, ref off);
                if (off + 10 > d.Length) return serviceTarget;
                int type = (d[off] << 8) | d[off + 1];
                int rdlen = (d[off + 8] << 8) | d[off + 9];
                off += 10;
                if (off + rdlen > d.Length) return serviceTarget;
                if (type == 33 && rdlen >= 6 && port == 0 &&
                    owner.EndsWith(wantedService, StringComparison.OrdinalIgnoreCase)) {
                    port = (d[off + 4] << 8) | d[off + 5];
                    int targetOffset = off + 6;
                    if (targetOffset < off + rdlen) serviceTarget = ReadName(d, ref targetOffset);
                }
                else if (type == 1 && rdlen == 4)
                {
                    // IPv4 is strongly preferred: a link-local IPv6 DACP target needs a scope id
                    ip = d[off] + "." + d[off + 1] + "." + d[off + 2] + "." + d[off + 3];
                }
                else if (type == 28 && rdlen == 16 && ip.Length == 0)
                {
                    var sb = new StringBuilder();
                    for (int k = 0; k < 16; k += 2) { if (k > 0) sb.Append(':'); sb.Append(d[off + k].ToString("x2")).Append(d[off + k + 1].ToString("x2")); }
                    ip = sb.ToString();
                }
                if (type == 1 && rdlen == 4) { try { candidates.Add(new IPAddress(new[] { d[off], d[off + 1], d[off + 2], d[off + 3] })); } catch { } }
                if (type == 28 && rdlen == 16) { var bb = new byte[16]; Array.Copy(d, off, bb, 0, 16); try { candidates.Add(new IPAddress(bb)); } catch { } }
                off += rdlen;
            }
            return serviceTarget;
        }

        /// <summary>Find the receiver's RTSP port from its DNS-SD advertisement.</summary>
        public static void DiscoverAirPlayPorts(int timeoutMs)
        {
            int port = ResolveServicePort("_airplay._tcp.local", timeoutMs);
            if (port > 0 && SnifferRef != null && SnifferRef.RtspPort != port)
            {
                SnifferRef.RtspPort = port;
                SnifferRef.SignalConfigurationChange();
                Log("AirPlay RTSP port discovered from _airplay._tcp mDNS: " + port);
            }
            port = ResolveServicePort("_raop._tcp.local", timeoutMs);
            if (port > 0 && SnifferRef != null && SnifferRef.RaopPort != port)
            {
                SnifferRef.RaopPort = port;
                SnifferRef.SignalConfigurationChange();
                Log("AirPlay RTSP port discovered from _raop._tcp mDNS: " + port);
            }
        }

        static int ResolveServicePort(string service, int timeoutMs)
        {
            var locals = new List<IPAddress>();
            if (SnifferRef != null)
            {
                foreach (var address in SnifferRef.LocalIPv4s)
                {
                    try { var parsed = IPAddress.Parse(address); if (!locals.Contains(parsed)) locals.Add(parsed); } catch { }
                }
            }
            if (locals.Count == 0) locals.Add(IPAddress.Any);

            foreach (var local in locals)
            {
                try
                {
                    var q = BuildQuery(service);
                    using (var u = local.Equals(IPAddress.Any)
                        ? new UdpClient(AddressFamily.InterNetwork)
                        : new UdpClient(new IPEndPoint(local, 0)))
                    {
                        u.Client.ReceiveTimeout = Math.Max(250, timeoutMs);
                        u.Ttl = 255;
                        u.Send(q, q.Length, new IPEndPoint(IPAddress.Parse("224.0.0.251"), 5353));
                        var end = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                        while (DateTime.UtcNow < end)
                        {
                            IPEndPoint ep = null;
                            byte[] response;
                            try { response = u.Receive(ref ep); }
                            catch (SocketException) { break; }
                            if (!local.Equals(IPAddress.Any) && !ep.Address.Equals(local)) continue;
                            int found = 0; string host = "";
                            ParseMdns(response, ref found, ref host, new List<IPAddress>(), service);
                            if (found > 0) return found;
                        }
                    }
                }
                catch (Exception ex) { Log("mDNS " + service + " query on " + local + " failed: " + ex.Message); }
            }
            return 0;
        }

        /// <summary>Use the receiver's own mDNS announcement if local multicast queries do not loop back.</summary>
        public static void ObserveAirPlayMdns(byte[] packet)
        {
            int port = 0; string host = "";
            ParseMdns(packet, ref port, ref host, new List<IPAddress>(), "_airplay._tcp.local");
            if (port > 0 && SnifferRef != null && SnifferRef.RtspPort != port)
            {
                SnifferRef.RtspPort = port;
                SnifferRef.SignalConfigurationChange();
                Log("AirPlay RTSP port discovered from local _airplay._tcp advertisement: " + port);
            }
            port = 0;
            ParseMdns(packet, ref port, ref host, new List<IPAddress>(), "_raop._tcp.local");
            if (port > 0 && SnifferRef != null && SnifferRef.RaopPort != port)
            {
                SnifferRef.RaopPort = port;
                SnifferRef.SignalConfigurationChange();
                Log("AirPlay RTSP port discovered from local _raop._tcp advertisement: " + port);
            }
        }
    }

    static Sniffer SnifferRef;
    static int AirPlayDiscoveryBusy;
    static int DacpDiscoveryBusy;
    static DateTime LastDacpTry = DateTime.MinValue;
    static DateTime LastStat = DateTime.MinValue;
    static DateTime LastTimelinePush = DateTime.MinValue;
    static bool HasTimelinePush = false;
    static DateTime LastAudioT = DateTime.MinValue;
    static long LastAudioN = 0;
    static double LastAudioRate = 0;
    static bool SawKeepAlive = false;
    static string ArtPath = "";

    static void DiscoverAirPlayPort(object ignored)
    {
        if (Interlocked.CompareExchange(ref AirPlayDiscoveryBusy, 1, 0) != 0) return;
        try
        {
            Dacp.DiscoverAirPlayPorts(900);
        }
        catch (Exception ex) { Log("AirPlay mDNS discovery failed: " + ex.Message); }
        finally { Interlocked.Exchange(ref AirPlayDiscoveryBusy, 0); }
    }

    static void RefreshDacpEndpoint(object state)
    {
        if (Interlocked.CompareExchange(ref DacpDiscoveryBusy, 1, 0) != 0) return;
        try
        {
            string oldHost = Dacp.Host;
            int oldPort = Dacp.Port;
            var request = (string[])state;
            string endpoint = Dacp.Resolve(request[0], request[1], 2000);
            if (!string.IsNullOrEmpty(endpoint) && (oldHost != Dacp.Host || oldPort != Dacp.Port))
                Log("DACP endpoint refreshed: '" + endpoint + "'");
        }
        catch (Exception ex) { Log("DACP endpoint refresh failed: " + ex.Message); }
        finally { Interlocked.Exchange(ref DacpDiscoveryBusy, 0); }
    }

    static void ResetCaptureSession()
    {
        SnifferRef.ResetSession();
        Dacp.SetToken("");
        ArtPath = "";
        SawKeepAlive = false;
        LastDacpTry = DateTime.MinValue;
        St.HasSessionGone = St.TokenSeen = false;
        St.SawAudio = St.LoggedWaiting = false;
        LastAudioN = SnifferRef.AudioPkts;
        LastAudioT = DateTime.MinValue;
        LastAudioRate = 0;
    }

    static void Tick()
    {
        bool hasPeer = !string.IsNullOrEmpty(SnifferRef.ActivePeer);
        var events = SnifferRef.Pump(St.HasData || hasPeer ? PollMs :
            Verbose || stopEvent == null ? 30000 : Timeout.Infinite);
        var now = DateTime.Now;
        if (stopEvent.WaitOne(0)) return;
        foreach (var rawEvent in events)
        {
          foreach (var e in rawEvent.Split('\n'))
          {
            if (e.Length == 0) continue;
            var p = e.Split('|');
            switch (p[0])
            {
                case "P":
                    {
                        var v = p[1].Split('/');
                        if (v.Length == 3)
                        {
                            double st, cur, end;
                            if (double.TryParse(v[0], out st) && double.TryParse(v[1], out cur) && double.TryParse(v[2], out end) && end > st)
                            {
                                double anchorJump = Math.Abs(st - St.Start);
                                double durJump = Math.Abs((end - st) - (St.End - St.Start));
                                if (St.Start != 0 && (anchorJump > 44100 || durJump > 44100))
                                {
                                    Log(string.Format("track changed (anchor {0}/{1} -> {2}/{3})", St.Start, St.End, st, end));
                                    St.Song = "";
                                    St.NewTrackUntil = now.AddSeconds(15); St.HasNewTrackWindow = true;
                                }
                                St.Start = st; St.End = end;
                                St.Dur = (end - st) / St.Rate;
                                St.Pos = (cur - st) / St.Rate;
                                St.LastProgress = now; St.LastAnchorAt = now; St.HasProgress = true;
                                St.HasData = true; St.HasSessionGone = false;
                                Smtc.SetTimeline(St.Pos, St.Dur);
                                LastTimelinePush = now; HasTimelinePush = true;
                                if (Verbose) Log(string.Format("timeline <- real progress {0:n1}s / {1:n1}s", St.Pos, St.Dur));
                            }
                        }
                        break;
                    }
                case "M":
                    {
                        var t = p.Length > 1 ? p[1] : "";
                        var a = p.Length > 2 ? p[2] : "";
                        var al = p.Length > 3 ? p[3] : "";
                        bool inWindow = St.HasNewTrackWindow && now < St.NewTrackUntil;
                        var res = ResolveMeta(t, a, al, St.Song, inWindow);
                        if (!string.IsNullOrEmpty(res.Song) && res.Song != St.Song)
                        {
                            St.Song = res.Song;
                            Log(string.Format("song > {0}  |  {1}  |  {2}   [{3}]", res.Song, res.Artist, res.Album, res.Source));
                            St.HasNewTrackWindow = false;
                        }
                        if (!string.IsNullOrEmpty(res.Artist)) St.Artist = res.Artist;
                        if (!string.IsNullOrEmpty(res.Album)) St.Album = res.Album;
                        var title = St.Song;
                        if (string.IsNullOrEmpty(title)) title = t;
                        if (!string.IsNullOrEmpty(title)) St.HasSessionGone = false;
                        if (!string.IsNullOrEmpty(title) && title != St.Published)
                        {
                            St.Published = title; St.HasData = true; St.HasSessionGone = false; St.LastMetaAt = now;
                            if (Smtc.Active) { Smtc.SetMeta(title, St.Artist, St.Album); Log("SMTC title -> " + title); }
                            else Log("metadata cached until the SMTC session registers: " + title);
                        }
                        break;
                    }
                case "A":
                    {
                        ArtPath = ArtFile;
                        if (Smtc.Active)
                        {
                            bool ok = Smtc.SetArtwork(ArtFile);
                            Log(string.Format("artwork applied ({0} bytes, thumbnail={1})", p[2], ok));
                        }
                        else Log("artwork cached until the SMTC session registers (" + p[2] + " bytes)");
                        break;
                    }
                case "D":
                    if (p.Length > 2 && p[2].Length > 0)
                    {
                        if (Dacp.Token != p[2]) LastDacpTry = DateTime.MinValue;
                        Dacp.SetToken(p[2]);
                        if (!St.TokenSeen) { St.TokenSeen = true; Log("AirPlay sender control is available."); }
                    }
                    break;
                case "K":
                    if (!SawKeepAlive) { SawKeepAlive = true; Log("RTSP keepalive received -> parser OK"); }
                    break;
                case "T":
                    if (!St.HasSessionGone) { St.HasSessionGone = true; St.SessionGoneAt = now; Log("RTSP TEARDOWN received -> sender is ending the AirPlay session"); }
                    break;
            }
          }
        }

        // ---- lazy SMTC registration
        if (!Smtc.Active && St.HasData)
        {
            Smtc.Start();
            if (Smtc.Active)
            {
                if (!string.IsNullOrEmpty(St.Published)) Smtc.SetMeta(St.Published, St.Artist, St.Album);
                if (St.Dur > 0) Smtc.SetTimeline(St.Pos, St.Dur);
                if (!string.IsNullOrEmpty(ArtPath) && File.Exists(ArtPath))
                    Log("artwork applied at registration (thumbnail=" + Smtc.SetArtwork(ArtPath) + ")");
            }
        }
        string peer = SnifferRef.ActivePeer, token = Dacp.Token;
        string deviceName = SnifferRef.DeviceName;
        Smtc.RefreshIdentity(deviceName.Length == 0 ? Dacp.DeviceNameFor(peer) : deviceName);

        // ---- sender service discovery for the card title and DACP control
        if (!string.IsNullOrEmpty(peer) && !string.IsNullOrEmpty(token) &&
            (now - LastDacpTry).TotalSeconds >= (Dacp.Port == 0 ? 5 : 30))
        {
            LastDacpTry = now;
            ThreadPool.QueueUserWorkItem(RefreshDacpEndpoint, new[] { peer, token });
        }
        // ---- stats
        if (Verbose && (now - LastStat).TotalSeconds >= 30)
        {
            LastStat = now;
            Log(string.Format("stats: frames={0} rtsp[{1}]={2} audio={3:n0}/s title='{4}' status={5} pos={6:n1}/{7:n1} smtc={8} ctl[smtc={9} sent={10}]",
                SnifferRef.Frames, SnifferRef.RtspPort, SnifferRef.RtspPackets, LastAudioRate, St.Published, St.Status, St.Pos, St.Dur, Smtc.Active,
                Dacp.SmtcEvents, Dacp.Sent));
        }

        // ---- audio rate (large UDP packets) -> liveness fallback / "is the stream alive"
        long at = SnifferRef.AudioPkts;
        if (at > LastAudioN) St.SawAudio = true;
        if (LastAudioT == DateTime.MinValue) { LastAudioN = at; LastAudioT = now; LastAudioRate = 0; }
        else
        {
            double dt = (now - LastAudioT).TotalSeconds;
            if (dt >= 0.25) { LastAudioRate = (at - LastAudioN) / dt; LastAudioN = at; LastAudioT = now; }
        }
        // Playback state follows large UDP packets from the active AirPlay peer to any
        // local interface, covering receiver-specific dynamic audio ports.
        St.AudioOn = LastAudioRate > 0;
        // Deliberately NOT "St.HasData = true" here: audio flowing alone must not register the
        // session. The card appears only once the iPhone reports real song data (metadata or a
        // progress/timeline anchor), which is what the user asked for.
        if (St.AudioOn && !St.HasData && !Smtc.Active && !St.LoggedWaiting)
        {
            St.LoggedWaiting = true;
            Log("audio is flowing but no song data yet -> SMTC stays unregistered until the iPhone reports");
        }

        // ---- playback state: only observed large audio packets indicate Playing.
        if (St.HasData || St.AudioOn)
        {
            string want = St.AudioOn ? "Playing" : "Paused";
            if (want != St.Status)
            {
                St.Status = want;
                Smtc.SetStatus(want);
                Log(string.Format("state -> {0}  (large audio packets {1:n0}/s; pos {2:n1}/{3:n1})",
                    want, LastAudioRate, St.Pos, St.Dur));
            }
        }

        // ---- timeline drift guard (Windows interpolates between real pushes)
        if (St.Status == "Playing" && St.Dur > 0 && St.HasProgress)
        {
            if (!HasTimelinePush || (now - LastTimelinePush).TotalSeconds >= DriftGuardSec)
            {
                HasTimelinePush = true; LastTimelinePush = now;
                Smtc.SetTimeline(St.Pos + (now - St.LastProgress).TotalSeconds, St.Dur);
                if (Verbose) Log("timeline refresh (drift guard)");
            }
        }

        // Only a teardown or closure of the media control connection ends a published session.
        if (SnifferRef.ConnClosed)
        {
            SnifferRef.ConnClosed = false;
            if (!St.HasSessionGone) { St.HasSessionGone = true; St.SessionGoneAt = now; Log("control connection closed (FIN/RST) -> AirPlay session ending"); }
        }
        bool gone = St.HasSessionGone && (now - St.SessionGoneAt).TotalSeconds > DisconnectSecCfg;
        bool inactive = !string.IsNullOrEmpty(SnifferRef.ActivePeer) && !St.AudioOn &&
            DateTime.UtcNow - SnifferRef.LastControlAt > TimeSpan.FromSeconds(30);
        if (St.HasData && gone)
        {
            Log("AirPlay control connection ended; withdrawing the media session.");
            Smtc.Stop();
            St.Published = ""; St.Song = ""; St.Artist = ""; St.Album = "";
            St.Pos = 0; St.Dur = 0; St.HasProgress = false; St.Start = 0; St.End = 0;
            St.HasData = false; St.AudioOn = false; St.SawAudio = false; St.LoggedWaiting = false;
            St.Status = "Paused"; St.TokenSeen = false; St.HasSessionGone = false;
            St.LastProgress = DateTime.MinValue; St.LastMetaAt = DateTime.MinValue; St.LastAnchorAt = DateTime.MinValue;
            ResetCaptureSession();
        }
        else if (!St.HasData && inactive)
        {
            ResetCaptureSession();
        }
    }
}
