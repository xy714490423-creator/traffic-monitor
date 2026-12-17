using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Media;
using NetFlowGlass.Interop;
using NetFlowGlass.Models;
using NetFlowGlass.Services;

namespace NetFlowGlass.ViewModels;

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected bool SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}

public sealed class ConnectionDetailItem
{
    public int ProcessId { get; init; }
    public string ProtocolName { get; init; } = "";
    public string LocalEndpoint { get; init; } = "";
    public string RemoteEndpoint { get; init; } = "";
    public string LocalIp { get; init; } = "";
    public ushort LocalPort { get; init; }
    public string RemoteIp { get; init; } = "";
    public ushort RemotePort { get; init; }
    public string StateText { get; init; } = "";
    public bool CanCloseTcp { get; init; }
    public ActiveConnectionInfo? RawConnection { get; init; }
}

public sealed class RealtimeRowViewModel : ObservableObject
{
    private string _exeName = "";
    private string _displayName = "";
    private string _exePath = "";
    private AppCategory _category;
    private ImageSource? _icon;
    private long _downloadSpeed;
    private long _uploadSpeed;
    private int _connectionCount;
    private string _limitBadgeText = "";
    private bool _hasLimitBadge;
    private bool _isBlocked;
    private bool _isExpanded;

    public string AppKey { get; }

    public RealtimeRowViewModel(string appKey)
    {
        AppKey = appKey;
    }

    public string ExeName
    {
        get => _exeName;
        set
        {
            if (SetField(ref _exeName, value))
            {
                OnPropertyChanged(nameof(CanThrottle));
                OnPropertyChanged(nameof(ShowCannotThrottleLabel));
            }
        }
    }
    public string DisplayName { get => _displayName; set => SetField(ref _displayName, value); }
    public string ExePath { get => _exePath; set => SetField(ref _exePath, value); }
    public ImageSource? Icon { get => _icon; set => SetField(ref _icon, value); }

    public bool CanThrottle => !FormatUtils.IsNonThrottlableKernelProcess(_exeName, AppKey);
    public bool ShowCannotThrottleLabel => !CanThrottle;

    public AppCategory Category
    {
        get => _category;
        set
        {
            if (SetField(ref _category, value))
                OnPropertyChanged(nameof(CategoryText));
        }
    }

    public string CategoryText => _category.ToDisplayText();

    public long DownloadSpeed
    {
        get => _downloadSpeed;
        set
        {
            if (SetField(ref _downloadSpeed, value))
                OnPropertyChanged(nameof(DownloadSpeedText));
        }
    }

    public string DownloadSpeedText => FormatUtils.FormatSpeed(_downloadSpeed);

    public long UploadSpeed
    {
        get => _uploadSpeed;
        set
        {
            if (SetField(ref _uploadSpeed, value))
                OnPropertyChanged(nameof(UploadSpeedText));
        }
    }

    public string UploadSpeedText => FormatUtils.FormatSpeed(_uploadSpeed);

    public int ConnectionCount
    {
        get => _connectionCount;
        set => SetField(ref _connectionCount, value);
    }

    public string LimitBadgeText { get => _limitBadgeText; set => SetField(ref _limitBadgeText, value); }
    public bool HasLimitBadge { get => _hasLimitBadge; set => SetField(ref _hasLimitBadge, value); }
    public bool IsBlocked
    {
        get => _isBlocked;
        set
        {
            if (SetField(ref _isBlocked, value))
                OnPropertyChanged(nameof(BlockMenuHeader));
        }
    }

    public string BlockMenuHeader => _isBlocked ? "恢复该程序联网" : "禁止该程序联网";

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetField(ref _isExpanded, value))
                OnPropertyChanged(nameof(ExpandChevron));
        }
    }

    public string ExpandChevron => _isExpanded ? "▴" : "▾";

    public ObservableCollection<ConnectionDetailItem> InlineConnections { get; } = new();

    public void UpdateFromSnapshot(RealtimeAppSnapshot snap)
    {
        ExeName = snap.Metadata.ExeName;
        DisplayName = snap.Metadata.DisplayName;
        ExePath = snap.Metadata.ExePath;
        Category = snap.Metadata.Category;
        Icon = snap.Metadata.Icon;
        DownloadSpeed = snap.DownloadSpeedBytesPerSec;
        UploadSpeed = snap.UploadSpeedBytesPerSec;
        ConnectionCount = snap.ConnectionCount;

        if (snap.ActiveRule != null)
        {
            IsBlocked = snap.ActiveRule.IsBlocked;
            if (snap.ActiveRule.IsBlocked)
            {
                LimitBadgeText = "已禁网";
                HasLimitBadge = true;
            }
            else
            {
                var parts = new List<string>(2);
                if (snap.ActiveRule.DownloadLimitBytesPerSec > 0)
                    parts.Add($"限下 {FormatUtils.FormatLimit(snap.ActiveRule.DownloadLimitBytesPerSec)}");
                if (snap.ActiveRule.UploadLimitBytesPerSec > 0)
                    parts.Add($"限上 {FormatUtils.FormatLimit(snap.ActiveRule.UploadLimitBytesPerSec)}");
                LimitBadgeText = string.Join(" · ", parts);
                HasLimitBadge = parts.Count > 0;
            }
        }
        else
        {
            IsBlocked = false;
            LimitBadgeText = "";
            HasLimitBadge = false;
        }

        if (IsExpanded)
        {
            RefreshInlineConnections(snap.Connections);
        }
    }

    public void RefreshInlineConnections(IReadOnlyList<ActiveConnectionInfo> conns)
    {
        InlineConnections.Clear();
        foreach (var c in conns.Take(12))
        {
            InlineConnections.Add(new ConnectionDetailItem
            {
                ProcessId = c.ProcessId,
                ProtocolName = c.ProtocolName,
                LocalIp = c.LocalAddress.ToString(),
                LocalPort = c.LocalPort,
                RemoteIp = c.RemotePort == 0 ? "*" : c.RemoteAddress.ToString(),
                RemotePort = c.RemotePort,
                LocalEndpoint = $"{c.LocalAddress}:{c.LocalPort}",
                RemoteEndpoint = c.RemotePort == 0 ? "*:*" : $"{c.RemoteAddress}:{c.RemotePort}",
                StateText = c.StateText,
                CanCloseTcp = c.Protocol == 6 && !c.IsIPv6 && c.State == TcpState.Established,
                RawConnection = c,
            });
        }
    }
}

public sealed class HistoryRowViewModel : ObservableObject
{
    public required string AppKey { get; init; }
    public required string ExeName { get; init; }
    public required string DisplayName { get; init; }
    public required string ExePath { get; init; }
    public required AppCategory Category { get; init; }
    public required ImageSource? Icon { get; init; }
    public required long DownloadBytes { get; init; }
    public required long UploadBytes { get; init; }
    public long TotalBytes => DownloadBytes + UploadBytes;

    public string CategoryText => Category.ToDisplayText();
    public string DownloadText => FormatUtils.FormatBytes(DownloadBytes);
    public string UploadText => FormatUtils.FormatBytes(UploadBytes);
    public string TotalText => FormatUtils.FormatBytes(TotalBytes);

    public bool CanThrottle => !FormatUtils.IsNonThrottlableKernelProcess(ExeName, AppKey);
    public bool ShowCannotThrottleLabel => !CanThrottle;

    private string _limitBadgeText = "";
    private bool _hasLimitBadge;
    private bool _isBlocked;

    public string LimitBadgeText { get => _limitBadgeText; set => SetField(ref _limitBadgeText, value); }
    public bool HasLimitBadge { get => _hasLimitBadge; set => SetField(ref _hasLimitBadge, value); }
    public bool IsBlocked
    {
        get => _isBlocked;
        set
        {
            if (SetField(ref _isBlocked, value))
                OnPropertyChanged(nameof(BlockMenuHeader));
        }
    }

    public string BlockMenuHeader => _isBlocked ? "恢复该程序联网" : "禁止该程序联网";

    public void ApplyRuleBadge(SpeedLimitRule? rule)
    {
        if (rule == null)
        {
            IsBlocked = false;
            LimitBadgeText = "";
            HasLimitBadge = false;
            return;
        }

        IsBlocked = rule.IsBlocked;
        if (rule.IsBlocked)
        {
            LimitBadgeText = "已禁网";
            HasLimitBadge = true;
            return;
        }

        var parts = new List<string>(2);
        if (rule.DownloadLimitBytesPerSec > 0)
            parts.Add($"限下 {FormatUtils.FormatLimit(rule.DownloadLimitBytesPerSec)}");
        if (rule.UploadLimitBytesPerSec > 0)
            parts.Add($"限上 {FormatUtils.FormatLimit(rule.UploadLimitBytesPerSec)}");
        LimitBadgeText = string.Join(" · ", parts);
        HasLimitBadge = parts.Count > 0;
    }
}

public sealed class SpeedLimitRuleRowViewModel : ObservableObject
{
    public required SpeedLimitRule Rule { get; init; }
    public required ImageSource? Icon { get; init; }

    public string ExeName => Rule.ExeName;
    public string DisplayName => string.IsNullOrWhiteSpace(Rule.DisplayName) ? Rule.ExeName : Rule.DisplayName;
    public string MatchModeTag => Rule.IsBlocked
        ? "禁止联网"
        : (Rule.MatchByFileName ? "同名通配" : "指定路径");

    public string DownloadLimitText => Rule.IsBlocked ? "已禁网" : FormatUtils.FormatLimit(Rule.DownloadLimitBytesPerSec);
    public string UploadLimitText => Rule.IsBlocked ? "已禁网" : FormatUtils.FormatLimit(Rule.UploadLimitBytesPerSec);
}

public sealed class ConnectionGroupViewModel : ObservableObject
{
    private bool _isExpanded;

    public required string AppKey { get; init; }
    public required string ExeName { get; init; }
    public required string DisplayName { get; init; }
    public required string ExePath { get; init; }
    public required ImageSource? Icon { get; init; }
    public required List<ConnectionDetailItem> Connections { get; init; }

    public string CountText => $"{Connections.Count}个";
    public bool CanThrottle => !FormatUtils.IsNonThrottlableKernelProcess(ExeName, AppKey);
    public bool ShowCannotThrottleLabel => !CanThrottle;

    public bool IsExpanded
    {
        get => _isExpanded;
        set
        {
            if (SetField(ref _isExpanded, value))
                OnPropertyChanged(nameof(ExpandChevron));
        }
    }

    public string ExpandChevron => _isExpanded ? "▴" : "▾";
}
