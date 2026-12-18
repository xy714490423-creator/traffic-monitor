using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Interop;
using NetFlowGlass.Interop;
using NetFlowGlass.Models;
using NetFlowGlass.Services;
using NetFlowGlass.Views;

namespace NetFlowGlass.Tests;

internal static class Program
{
    private static int _passed;

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new Exception("ASSERTION FAILED: " + message);
        _passed++;
    }

    public static int Main()
    {
        try
        {
            TestWinDivertStructLayout();
            TestPacketParserIPv4AndIPv6();
            TestTokenBucketShaperAccuracy();
            TestConfigAndHistoryStore();
            TestFormattingAndClassification();
            TestFloatingCapsuleAltTabStealth();

            Console.WriteLine($"ALL_TESTS_PASSED ({_passed} assertions verified)");
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine(ex.ToString());
            return 1;
        }
    }

    private static unsafe void TestWinDivertStructLayout()
    {
        Assert(Marshal.SizeOf<WinDivertAddress>() == 80, $"WinDivertAddress size must be 80, got {Marshal.SizeOf<WinDivertAddress>()}");
        Assert(Marshal.SizeOf<WinDivertDataFlow>() == 64, $"WinDivertDataFlow size must be 64, got {Marshal.SizeOf<WinDivertDataFlow>()}");

        WinDivertAddress addr = default;
        byte* basePtr = (byte*)&addr;
        Assert((byte*)&addr.Timestamp - basePtr == 0, "Timestamp offset == 0");
        Assert((byte*)&addr.FlagsBitfield - basePtr == 8, "FlagsBitfield offset == 8");
        Assert((byte*)&addr.Reserved2 - basePtr == 12, "Reserved2 offset == 12");
        Assert((byte*)&addr.Flow.EndpointId - basePtr == 16, "Flow.EndpointId offset == 16");
        Assert((byte*)&addr.Flow.ProcessId - basePtr == 32, "Flow.ProcessId offset == 32");
        Assert((byte*)&addr.Flow.LocalPort - basePtr == 68, "Flow.LocalPort offset == 68");
        Assert((byte*)&addr.Flow.RemotePort - basePtr == 70, "Flow.RemotePort offset == 70");
        Assert((byte*)&addr.Flow.Protocol - basePtr == 72, "Flow.Protocol offset == 72");

        // Layer = 2 (Flow), Event = 1 (FlowEstablished), Sniffed = 1 (bit 16), Outbound = 1 (bit 17), IPv6 = 1 (bit 20)
        addr.FlagsBitfield = 2u | (1u << 8) | (1u << 16) | (1u << 17) | (1u << 20);
        Assert(addr.Layer == 2, "Layer bitfield");
        Assert(addr.Event == WinDivertEvent.FlowEstablished, "Event bitfield");
        Assert(addr.Sniffed, "Sniffed bitfield");
        Assert(addr.Outbound, "Outbound bitfield");
        Assert(!addr.Loopback, "Loopback false");
        Assert(!addr.Impostor, "Impostor false");
        Assert(addr.IPv6, "IPv6 true");
    }

    private static void TestPacketParserIPv4AndIPv6()
    {
        // 1. IPv4 TCP packet (IHL=20, proto=6, src=54321, dst=443)
        byte[] ipv4Tcp = new byte[40];
        ipv4Tcp[0] = 0x45; // v4, IHL=5 (20B)
        ipv4Tcp[9] = 6;    // TCP
        ipv4Tcp[20] = (byte)(54321 >> 8);
        ipv4Tcp[21] = (byte)(54321 & 0xFF);
        ipv4Tcp[22] = (byte)(443 >> 8);
        ipv4Tcp[23] = (byte)(443 & 0xFF);

        Assert(PacketParser.TryParsePorts(ipv4Tcp, isOutbound: true, out byte p1, out ushort lp1, out ushort rp1), "IPv4 TCP outbound parse");
        Assert(p1 == 6 && lp1 == 54321 && rp1 == 443, "IPv4 TCP outbound ports");

        Assert(PacketParser.TryParsePorts(ipv4Tcp, isOutbound: false, out byte p2, out ushort lp2, out ushort rp2), "IPv4 TCP inbound parse");
        Assert(p2 == 6 && lp2 == 443 && rp2 == 54321, "IPv4 TCP inbound ports");

        // 2. IPv4 UDP with 4B options (IHL=24, proto=17, src=19800, dst=3478)
        byte[] ipv4OptUdp = new byte[36];
        ipv4OptUdp[0] = 0x46; // v4, IHL=6 (24B)
        ipv4OptUdp[9] = 17;   // UDP
        ipv4OptUdp[24] = (byte)(19800 >> 8);
        ipv4OptUdp[25] = (byte)(19800 & 0xFF);
        ipv4OptUdp[26] = (byte)(3478 >> 8);
        ipv4OptUdp[27] = (byte)(3478 & 0xFF);

        Assert(PacketParser.TryParsePorts(ipv4OptUdp, isOutbound: true, out byte p3, out ushort lp3, out ushort rp3), "IPv4 options UDP");
        Assert(p3 == 17 && lp3 == 19800 && rp3 == 3478, "IPv4 options UDP ports");

        // 3. IPv4 non-initial fragment -> must return false
        ipv4Tcp[6] = 0x00;
        ipv4Tcp[7] = 0x20; // fragment offset = 32
        Assert(!PacketParser.TryParsePorts(ipv4Tcp, isOutbound: true, out _, out _, out _), "IPv4 non-zero fragment skipped");

        // 4. IPv6 UDP with Hop-by-Hop (0) + Fragment (44, offset=0) -> UDP (17)
        byte[] ipv6ExtUdp = new byte[40 + 8 + 8 + 8];
        ipv6ExtUdp[0] = 0x60; // v6
        ipv6ExtUdp[6] = 0;    // NextHdr = Hop-by-Hop
        // Hop-by-Hop at 40..47
        ipv6ExtUdp[40] = 44;  // NextHdr = Fragment
        ipv6ExtUdp[41] = 0;   // ExtLen = (0 + 1) * 8 = 8
        // Fragment at 48..55
        ipv6ExtUdp[48] = 17;  // NextHdr = UDP
        ipv6ExtUdp[50] = 0;   // Frag offset = 0
        ipv6ExtUdp[51] = 1;   // M flag = 1, but offset = 0 (first fragment has UDP header!)
        // UDP at 56..63
        ipv6ExtUdp[56] = (byte)(51413 >> 8);
        ipv6ExtUdp[57] = (byte)(51413 & 0xFF);
        ipv6ExtUdp[58] = (byte)(6881 >> 8);
        ipv6ExtUdp[59] = (byte)(6881 & 0xFF);

        Assert(PacketParser.TryParsePorts(ipv6ExtUdp, isOutbound: true, out byte p6, out ushort lp6, out ushort rp6), "IPv6 ext UDP parse");
        Assert(p6 == 17 && lp6 == 51413 && rp6 == 6881, "IPv6 ext UDP ports");
    }

    private static void TestTokenBucketShaperAccuracy()
    {
        const long fakeFreq = 1_000_000L; // 1 tick = 1 microsecond

        // Test 1: Ultra-low 10 KB/s (10,240 B/s) with 1500B MTU packets over 10 seconds
        var lowShaper = new TokenBucketShaper(10 * 1024, fakeFreq);
        long now = 1_000_000L;
        lowShaper.UpdateLimit(10 * 1024, now);

        long acceptedBytes10k = 0;
        int dropped10k = 0;
        // Offer 1 packet every 20ms (50 pkt/s = 75 KB/s offered load) over 10 seconds (500 packets)
        for (int i = 0; i < 500; i++)
        {
            var d = lowShaper.EvaluatePacket(1500, now);
            if (d.Action == ShaperAction.SendNow || d.Action == ShaperAction.Delay)
                acceptedBytes10k += 1500;
            else
                dropped10k++;
            now += 20_000; // +20ms
        }

        // Expected over 10s at 10,240 B/s = ~102,400 bytes (+ initial ~3,200B burst + ~4,800B queue tail = ~110,400B max)
        Assert(acceptedBytes10k >= 95_000 && acceptedBytes10k <= 115_000,
            $"10KB/s shaper over 10s accepted {acceptedBytes10k} bytes (expected 95k..115k)");
        Assert(dropped10k > 350, "10KB/s shaper tail-dropped excess packets");

        // Test 2: Tencent Video QQLive.exe 150 KB/s (153,600 B/s) with 1400B packets over 10 seconds
        var midShaper = new TokenBucketShaper(150 * 1024, fakeFreq);
        now = 10_000_000L;
        midShaper.UpdateLimit(150 * 1024, now);

        long acceptedBytes150k = 0;
        // Offer 1 packet every 2ms (500 pkt/s = 700 KB/s offered load) over 10 seconds (5000 packets)
        for (int i = 0; i < 5000; i++)
        {
            var d = midShaper.EvaluatePacket(1400, now);
            if (d.Action != ShaperAction.Drop)
                acceptedBytes150k += 1400;
            now += 2_000; // +2ms
        }

        // Expected over 10s at 153,600 B/s = ~1,536,000 bytes (+ ~30KB burst + ~38KB queue = ~1.60MB max)
        Assert(acceptedBytes150k >= 1_480_000 && acceptedBytes150k <= 1_630_000,
            $"150KB/s shaper over 10s accepted {acceptedBytes150k} bytes (expected 1.48M..1.63M)");
    }

    private static void TestConfigAndHistoryStore()
    {
        string tmpDir = Path.Combine(Path.GetTempPath(), "NetFlowGlass_UnitTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigAndHistoryStore(tmpDir);
            var today = new DateOnly(2026, 12, 18);

            store.RecordTraffic("path:d:\\qqlive.exe", "QQLive.exe", "腾讯视频", @"D:\QQLive\QQLive.exe", 10_000, 5_000, today);
            store.RecordTraffic("path:d:\\qqlive.exe", "QQLive.exe", "腾讯视频", @"D:\QQLive\QQLive.exe", 20_000, 15_000, today.AddDays(-2));
            store.RecordTraffic("path:d:\\steam.exe", "steam.exe", "Steam", @"D:\Steam\steam.exe", 100_000, 1_000, today.AddDays(-10));
            store.FlushHistoryIfDirty();

            // Reload from disk to verify persistence
            var reloaded = new ConfigAndHistoryStore(tmpDir);

            var qToday = reloaded.QueryHistory(today, today);
            Assert(qToday.TotalDownload == 10_000 && qToday.TotalUpload == 5_000, "Today query");

            var todayTotals = reloaded.QueryTodayTotals(today);
            Assert(todayTotals.TodayDownload == 10_000 && todayTotals.TodayUpload == 5_000, "QueryTodayTotals today");

            // Midnight 00:00 rollover must reset right-column daily totals to (0, 0) automatically!
            var nextMidnightTotals = reloaded.QueryTodayTotals(today.AddDays(1));
            Assert(nextMidnightTotals.TodayDownload == 0 && nextMidnightTotals.TodayUpload == 0, "Midnight 00:00 reset to 0");

            var q3Days = reloaded.QueryHistory(today.AddDays(-2), today);
            Assert(q3Days.TotalDownload == 30_000 && q3Days.TotalUpload == 20_000, "Last 3 days query");

            var qAll = reloaded.QueryHistory(null, null);
            Assert(qAll.TotalDownload == 130_000 && qAll.TotalUpload == 21_000 && qAll.Apps.Count == 2, "All history query");

            // Wildcard filename rule survives version directory changes!
            int added = reloaded.AddCommonPcdnUploadPresets();
            Assert(added >= 10, "Added PCDN presets");
            Assert(reloaded.AddCommonPcdnUploadPresets() == 0, "Idempotent PCDN presets");

            var matchV1 = reloaded.FindMatchingRule("QQLive.exe", @"C:\Program Files\Tencent\QQLive\v1.0\QQLive.exe");
            var matchV2 = reloaded.FindMatchingRule("QQLive.exe", @"D:\Apps\QQLive\2026.12\QQLive.exe");
            Assert(matchV1 != null && matchV1.UploadLimitBytesPerSec == 150 * 1024, "Wildcard rule match v1");
            Assert(matchV2 != null && matchV2.UploadLimitBytesPerSec == 150 * 1024, "Wildcard rule match v2 after update");

            reloaded.ClearHistory();
            Assert(reloaded.QueryHistory(null, null).TotalDownload == 0, "ClearHistory works");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    private static void TestFormattingAndClassification()
    {
        Assert(FormatUtils.FormatSpeed(0) == "0B/s", "0 speed");
        Assert(FormatUtils.FormatSpeed(856) == "856B/s", "856B/s");
        Assert(FormatUtils.FormatSpeed(150 * 1024) == "150.0KB/s", "150.0KB/s");
        Assert(FormatUtils.FormatLimit(0) == "无限制", "Unlimited label");
        Assert(FormatUtils.ClassifyExecutable("System", "") == AppCategory.SystemApp, "System category");
        Assert(FormatUtils.ClassifyExecutable("5.4.7.340.tmp", @"C:\Temp\5.4.7.340.tmp", checkFileExists: true) == AppCategory.InvalidApp, "Invalid tmp category");

        // UpdateService version comparison tests
        Assert(!UpdateService.IsRemoteNewer("1.0.0", "v1.0"), "v1.0 is not newer than 1.0.0");
        Assert(!UpdateService.IsRemoteNewer("1.0.0", "1.0.0"), "1.0.0 is not newer than 1.0.0");
        Assert(UpdateService.IsRemoteNewer("1.0.0", "v1.0.1"), "v1.0.1 is newer than 1.0.0");
        Assert(UpdateService.IsRemoteNewer("1.0.0", "v1.1"), "v1.1 is newer than 1.0.0");
        Assert(UpdateService.IsRemoteNewer("1.0.0", "2.0.0"), "2.0.0 is newer than 1.0.0");
        Assert(UpdateService.ParseNormalizedVersion(UpdateService.CurrentVersionString) >= new Version(1, 0, 7),
            $"Assembly-bound CurrentVersionString must be >= 1.0.7, got {UpdateService.CurrentVersionString}");
        Assert(!UpdateService.IsRemoteNewer(UpdateService.CurrentVersionString, "1.0.6"),
            "CurrentVersionString must never treat older 1.0.6 as an update");

        // Smart driver-skip OTA extraction tests (prevents %TEMP% WinDivert64.sys antivirus alerts)
        string otaTestRoot = Path.Combine(Path.GetTempPath(), "NetFlow_SmartOtaUnitTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            string mockAppWithDriver = Path.Combine(otaTestRoot, "app_with_driver");
            string mockAppWithoutDriver = Path.Combine(otaTestRoot, "app_missing_driver");
            string extractWhenPresent = Path.Combine(otaTestRoot, "extract_present");
            string extractWhenMissing = Path.Combine(otaTestRoot, "extract_missing");
            Directory.CreateDirectory(mockAppWithDriver);
            Directory.CreateDirectory(mockAppWithoutDriver);

            // Dummy 16KB zero-filled placeholder (not real driver bytes, safe & fast)
            File.WriteAllBytes(Path.Combine(mockAppWithDriver, "WinDivert64.sys"), new byte[16_384]);

            using var zipMs = new MemoryStream();
            using (var za = new ZipArchive(zipMs, ZipArchiveMode.Create, leaveOpen: true))
            {
                using (var s1 = za.CreateEntry("NetFlowMonitor.exe").Open())
                    s1.Write(new byte[] { 1, 2, 3, 4 });
                using (var s2 = za.CreateEntry("NetFlowMonitor.dll").Open())
                    s2.Write(new byte[] { 5, 6, 7, 8 });
                using (var s3 = za.CreateEntry("WinDivert64.sys").Open())
                    s3.Write(new byte[16_384]);
                using (var s4 = za.CreateEntry("data/rules.json").Open())
                    s4.Write(new byte[] { 9, 9 });
            }

            zipMs.Position = 0;
            int countPresent = UpdateService.ExtractUpdateArchiveSmart(zipMs, extractWhenPresent, mockAppWithDriver);
            Assert(countPresent == 2, $"Expected 2 extracted files when driver exists, got {countPresent}");
            Assert(File.Exists(Path.Combine(extractWhenPresent, "NetFlowMonitor.exe")), "Main exe extracted");
            Assert(!File.Exists(Path.Combine(extractWhenPresent, "WinDivert64.sys")), "WinDivert64.sys skipped in Temp when already in appDir!");
            Assert(!Directory.Exists(Path.Combine(extractWhenPresent, "data")), "User data/ folder never extracted");

            zipMs.Position = 0;
            int countMissing = UpdateService.ExtractUpdateArchiveSmart(zipMs, extractWhenMissing, mockAppWithoutDriver);
            Assert(countMissing == 3, $"Expected 3 extracted files when driver missing, got {countMissing}");
            Assert(File.Exists(Path.Combine(extractWhenMissing, "WinDivert64.sys")), "WinDivert64.sys restored when missing from appDir");
        }
        finally
        {
            try { Directory.Delete(otaTestRoot, recursive: true); } catch { }
        }

        // Idle & System non-throttlable kernel check + widget speed formatting
        Assert(FormatUtils.IsNonThrottlableKernelProcess("Idle"), "Idle is non-throttlable");
        Assert(FormatUtils.IsNonThrottlableKernelProcess("System"), "System is non-throttlable");
        Assert(!FormatUtils.IsNonThrottlableKernelProcess("QQLive.exe"), "QQLive.exe is throttlable");
        Assert(FormatUtils.FormatCompactDockSpeed(43300) == "42K", "Compact dock speed 42K");
        Assert(FormatUtils.FormatWidgetTotalBytes(1_224_065_679L) == "1.14GB", "Widget total 1.14GB");

        // Capsule floating opacity persistence & clamping tests
        string tmpDir = Path.Combine(Path.GetTempPath(), "NetFlow_CapsuleOpacityTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            var store = new ConfigAndHistoryStore(tmpDir);
            Assert(Math.Abs(store.GetSettings().FloatingOpacity - 0.86) < 0.001, "Default capsule opacity 0.86");
            store.UpdateSettings(s => s.FloatingOpacity = 0.42);
            var reloaded = new ConfigAndHistoryStore(tmpDir);
            Assert(Math.Abs(reloaded.GetSettings().FloatingOpacity - 0.42) < 0.001, "Persisted capsule opacity 0.42");
            reloaded.UpdateSettings(s => s.FloatingOpacity = 0.02);
            var clampedLow = new ConfigAndHistoryStore(tmpDir);
            Assert(Math.Abs(clampedLow.GetSettings().FloatingOpacity - 0.15) < 0.001, "Clamped minimum capsule opacity 0.15");
            clampedLow.UpdateSettings(s => s.FloatingOpacity = 2.5);
            var clampedHigh = new ConfigAndHistoryStore(tmpDir);
            Assert(Math.Abs(clampedHigh.GetSettings().FloatingOpacity - 1.0) < 0.001, "Clamped maximum capsule opacity 1.0");

            // Tri-Fold mode persistence & backward-compatible default=true on legacy settings.json
            Assert(clampedHigh.GetSettings().FloatingTriFoldMode, "Default FloatingTriFoldMode is true");
            clampedHigh.UpdateSettings(s => s.FloatingTriFoldMode = false);
            var classicReloaded = new ConfigAndHistoryStore(tmpDir);
            Assert(!classicReloaded.GetSettings().FloatingTriFoldMode, "Persisted Classic Dual-Fold (false)");
            classicReloaded.UpdateSettings(s => s.FloatingTriFoldMode = true);
            var triReloaded = new ConfigAndHistoryStore(tmpDir);
            Assert(triReloaded.GetSettings().FloatingTriFoldMode, "Persisted Tri-Fold (true)");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }

        // Legacy settings.json without FloatingTriFoldMode property defaults to Tri-Fold enabled
        string legacyDir = Path.Combine(Path.GetTempPath(), "NetFlow_LegacyTriFoldTest_" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(legacyDir);
            File.WriteAllText(Path.Combine(legacyDir, "settings.json"), "{\"IsDarkMode\":true,\"FloatingDockEdge\":2,\"FloatingOpacity\":0.88}");
            var legacyStore = new ConfigAndHistoryStore(legacyDir);
            Assert(legacyStore.GetSettings().FloatingTriFoldMode, "Legacy settings.json upgrades cleanly to FloatingTriFoldMode=true");
        }
        finally
        {
            try { Directory.Delete(legacyDir, recursive: true); } catch { }
        }

        // Logarithmic 5-tick micro-gauge assertions
        Assert(FormatUtils.ComputeGaugeTickCount(0) == 0, "0 B/s => 0 ticks");
        Assert(FormatUtils.ComputeGaugeTickCount(200) == 0, "200 B/s => 0 ticks");
        Assert(FormatUtils.ComputeGaugeTickCount(12 * 1024) == 1, "12 KB/s => 1 tick");
        Assert(FormatUtils.ComputeGaugeTickCount(150 * 1024) == 2, "150 KB/s throttled upload => 2 ticks");
        Assert(FormatUtils.ComputeGaugeTickCount(800 * 1024) == 3, "800 KB/s => 3 ticks");
        Assert(FormatUtils.ComputeGaugeTickCount(4 * 1024 * 1024) == 4, "4 MB/s => 4 ticks");
        Assert(FormatUtils.ComputeGaugeTickCount(18 * 1024 * 1024) == 5, "18 MB/s => 5 ticks");

        double op0 = FormatUtils.ComputeGaugeTickOpacity(150 * 1024, 0, 0.18);
        double op1Low = FormatUtils.ComputeGaugeTickOpacity(40 * 1024, 1, 0.18);
        double op1High = FormatUtils.ComputeGaugeTickOpacity(220 * 1024, 1, 0.18);
        double op2Unlit = FormatUtils.ComputeGaugeTickOpacity(150 * 1024, 2, 0.18);
        Assert(Math.Abs(op0 - 1.0) < 0.001, "Lower bracket tick 0 is full 1.0 opacity at 150 KB/s");
        Assert(op1Low > 0.60 && op1High > op1Low && op1High <= 1.0, "Intra-bracket logarithmic brightness modulation");
        Assert(Math.Abs(op2Unlit - 0.18) < 0.001, "Higher unreached tick stays at unlit opacity");
    }

    private static void TestFloatingCapsuleAltTabStealth()
    {
        Exception? staError = null;
        var thread = new Thread(() =>
        {
            string tmpDir = Path.Combine(Path.GetTempPath(), "NetFlow_AltTabStealthTest_" + Guid.NewGuid().ToString("N"));
            try
            {
                // 1. Verify a plain unowned visible window WITHOUT WS_EX_TOOLWINDOW IS eligible for Alt+Tab
                var normalWin = new Window
                {
                    Title = "NormalVisibleWindow",
                    Width = 120,
                    Height = 80,
                    Left = -32000,
                    Top = -32000,
                    ShowActivated = false,
                };
                normalWin.Show();
                IntPtr normalHwnd = new WindowInteropHelper(normalWin).Handle;
                Assert(normalHwnd != IntPtr.Zero, "Normal test HWND created");
                Assert(DwmBackdropHelper.IsWindowEligibleForAltTab(normalHwnd),
                    "Unmodified visible window must be eligible for Alt+Tab before stealth style");

                // Applying tool-window stealth must immediately disqualify it from Alt+Tab
                Assert(DwmBackdropHelper.ApplyToolWindowStealth(normalHwnd),
                    "ApplyToolWindowStealth sets WS_EX_TOOLWINDOW and clears WS_EX_APPWINDOW");
                Assert(!DwmBackdropHelper.IsWindowEligibleForAltTab(normalHwnd),
                    "Stealth tool window must NOT be eligible for Alt+Tab");
                normalWin.Close();

                // 2. Verify actual FloatingSpeedWindow instance automatically applies WS_EX_TOOLWINDOW on Show()
                // and remains excluded from Alt+Tab even across Hide() -> Show() toggles!
                var store = new ConfigAndHistoryStore(tmpDir);
                var capsule = new FloatingSpeedWindow(store, () => { }, () => { })
                {
                    Left = -32000,
                    Top = -32000,
                };
                capsule.Show();
                IntPtr capsuleHwnd = new WindowInteropHelper(capsule).Handle;
                Assert(capsuleHwnd != IntPtr.Zero, "FloatingSpeedWindow HWND created");
                Assert(!capsule.ShowActivated, "FloatingSpeedWindow has ShowActivated=false");
                Assert(!DwmBackdropHelper.IsWindowEligibleForAltTab(capsuleHwnd),
                    "FloatingSpeedWindow must be invisible to Alt+Tab immediately on Show()");

                capsule.Hide();
                capsule.Show();
                Assert(!DwmBackdropHelper.IsWindowEligibleForAltTab(capsuleHwnd),
                    "FloatingSpeedWindow must stay invisible to Alt+Tab after Hide/Show cycle");
                capsule.Close();
            }
            catch (Exception ex)
            {
                staError = ex;
            }
            finally
            {
                try { Directory.Delete(tmpDir, recursive: true); } catch { }
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        if (staError != null)
            throw new Exception("STA Alt+Tab stealth test failed", staError);
    }
}
