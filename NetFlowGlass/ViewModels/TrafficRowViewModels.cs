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

public sealed class ConnectionDetailItem : ObservableObject
{
    private int _processId;
    private string _protocolName = "";
    private string _localEndpoint = "";
    private string _remoteEndpoint = "";
    private string _localIp = "";
    private ushort _localPort;
    private string _remoteIp = "";
    private ushort _remotePort;
    private string _stateText = "";
    private bool _canCloseTcp;
    private ActiveConnectionInfo? _rawConnection;
    private bool _isSummary;
    private int _summaryRemainingCount;

    public int ProcessId
    {
        get => _processId;
        set
        {
            if (SetField(ref _processId, value))
                OnPropertyChanged(nameof(PidDisplayText));
        }
    }

    public string ProtocolName { get => _protocolName; set => SetField(ref _protocolName, value); }
    public string LocalEndpoint { get => _localEndpoint; set => SetField(ref _localEndpoint, value); }
    public string RemoteEndpoint { get => _remoteEndpoint; set => SetField(ref _remoteEndpoint, value); }
    public string LocalIp { get => _localIp; set => SetField(ref _localIp, value); }
    public ushort LocalPort { get => _localPort; set => SetField(ref _localPort, value); }
    public string RemoteIp { get => _remoteIp; set => SetField(ref _remoteIp, value); }
    public ushort RemotePort { get => _remotePort; set => SetField(ref _remotePort, value); }
    public string StateText { get => _stateText; set => SetField(ref _stateText, value); }
    public bool CanCloseTcp { get => _canCloseTcp; set => SetField(ref _canCloseTcp, value); }
    public ActiveConnectionInfo? RawConnection { get => _rawConnection; set => SetField(ref _rawConnection, value); }

    public bool IsSummary
    {
        get => _isSummary;
        set
        {
            if (SetField(ref _isSummary, value))
                OnPropertyChanged(nameof(PidDisplayText));
        }
    }

    public string PidDisplayText => _isSummary ? "" : $"PID: {_processId}";

    public bool MatchesConnection(ActiveConnectionInfo c)
    {
        if (_isSummary || _rawConnection == null) return false;
        return _rawConnection.ProcessId == c.ProcessId &&
               _rawConnection.Protocol == c.Protocol &&
               _rawConnection.IsIPv6 == c.IsIPv6 &&
               _rawConnection.LocalPort == c.LocalPort &&
               _rawConnection.RemotePort == c.RemotePort &&
               _rawConnection.State == c.State &&
               _rawConnection.LocalAddress.Equals(c.LocalAddress) &&
               _rawConnection.RemoteAddress.Equals(c.RemoteAddress);
    }

    public bool MatchesSummary(int remainingCount)
        => _isSummary && _summaryRemainingCount == remainingCount;

    public void UpdateFromConnection(ActiveConnectionInfo c)
    {
        if (MatchesConnection(c)) return;

        string localIp = c.LocalAddress.ToString();
        string remoteIp = c.RemotePort == 0 ? "*" : c.RemoteAddress.ToString();

        _summaryRemainingCount = 0;
        IsSummary = false;
        ProcessId = c.ProcessId;
        ProtocolName = c.ProtocolName;
        LocalIp = localIp;
        LocalPort = c.LocalPort;
        RemoteIp = remoteIp;
        RemotePort = c.RemotePort;
        LocalEndpoint = $"{localIp}:{c.LocalPort}";
        RemoteEndpoint = c.RemotePort == 0 ? "*:*" : $"{remoteIp}:{c.RemotePort}";
        StateText = c.StateText;
        CanCloseTcp = c.Protocol == 6 && !c.IsIPv6 && c.State == TcpState.Established;
        RawConnection = c;
    }

    public void UpdateAsSummary(int remainingCount)
    {
        if (MatchesSummary(remainingCount)) return;

        _summaryRemainingCount = remainingCount;
        IsSummary = true;
        ProcessId = 0;
        ProtocolName = "···";
        LocalIp = "";
        LocalPort = 0;
        RemoteIp = "";
        RemotePort = 0;
        LocalEndpoint = $"+{remainingCount} 条更多";
        RemoteEndpoint = "";
        StateText = "可在「查看所有连接」查看全部";
        CanCloseTcp = false;
        RawConnection = null;
    }
}

internal static class RuleBadgeFormatter
{
    public static (bool IsBlocked, string BadgeText, bool HasBadge) Format(SpeedLimitRule? rule)
    {
        if (rule == null)
            return (false, "", false);

        if (rule.IsBlocked)
            return (true, "已禁网", true);

        long downLim = rule.DownloadLimitBytesPerSec;
        long upLim = rule.UploadLimitBytesPerSec;

        if (downLim > 0 && upLim > 0)
            return (false, $"限下 {FormatUtils.FormatLimit(downLim)} · 限上 {FormatUtils.FormatLimit(upLim)}", true);
        if (downLim > 0)
            return (false, $"限下 {FormatUtils.FormatLimit(downLim)}", true);
        if (upLim > 0)
            return (false, $"限上 {FormatUtils.FormatLimit(upLim)}", true);

        return (false, "", false);
    }
}

public sealed class RealtimeRowViewModel : ObservableObject
{
    private const int MaxInlineConnectionsDisplay = 12;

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

    // Cached rule fields to avoid formatting / allocating on unchanged 1s ticks
    private bool _lastRulePresent;
    private bool _lastRuleBlocked;
    private long _lastRuleDownLimit;
    private long _lastRuleUpLimit;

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

    public void ApplyRuleBadge(SpeedLimitRule? rule)
    {
        bool present = rule != null;
        bool blocked = rule?.IsBlocked ?? false;
        long downLim = rule?.DownloadLimitBytesPerSec ?? 0;
        long upLim = rule?.UploadLimitBytesPerSec ?? 0;

        if (present == _lastRulePresent &&
            blocked == _lastRuleBlocked &&
            downLim == _lastRuleDownLimit &&
            upLim == _lastRuleUpLimit)
        {
            return;
        }

        _lastRulePresent = present;
        _lastRuleBlocked = blocked;
        _lastRuleDownLimit = downLim;
        _lastRuleUpLimit = upLim;

        var (isBlocked, badgeText, hasBadge) = RuleBadgeFormatter.Format(rule);
        IsBlocked = isBlocked;
        LimitBadgeText = badgeText;
        HasLimitBadge = hasBadge;
    }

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

        ApplyRuleBadge(snap.ActiveRule);

        if (IsExpanded)
        {
            RefreshInlineConnections(snap.Connections);
        }
    }

    public void RefreshInlineConnections(IReadOnlyList<ActiveConnectionInfo> conns)
    {
        int totalCount = conns.Count;
        int shownCount = Math.Min(totalCount, MaxInlineConnectionsDisplay);
        int remainingCount = totalCount - shownCount;
        int targetCount = shownCount + (remainingCount > 0 ? 1 : 0);

        // Fast path: skip all mutations when displayed connection sequence is identical
        if (InlineConnections.Count == targetCount)
        {
            bool identical = true;
            for (int i = 0; i < shownCount; i++)
            {
                if (!InlineConnections[i].MatchesConnection(conns[i]))
                {
                    identical = false;
                    break;
                }
            }
            if (identical && remainingCount > 0)
            {
                identical = InlineConnections[shownCount].MatchesSummary(remainingCount);
            }
            if (identical)
            {
                return;
            }
        }

        // Reuse existing ConnectionDetailItem containers in-place; only grow/shrink tail delta
        for (int i = 0; i < shownCount; i++)
        {
            if (i < InlineConnections.Count)
            {
                InlineConnections[i].UpdateFromConnection(conns[i]);
            }
            else
            {
                var item = new ConnectionDetailItem();
                item.UpdateFromConnection(conns[i]);
                InlineConnections.Add(item);
            }
        }

        if (remainingCount > 0)
        {
            if (shownCount < InlineConnections.Count)
            {
                InlineConnections[shownCount].UpdateAsSummary(remainingCount);
            }
            else
            {
                var summary = new ConnectionDetailItem();
                summary.UpdateAsSummary(remainingCount);
                InlineConnections.Add(summary);
            }
        }

        while (InlineConnections.Count > targetCount)
        {
            InlineConnections.RemoveAt(InlineConnections.Count - 1);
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
        var (isBlocked, badgeText, hasBadge) = RuleBadgeFormatter.Format(rule);
        IsBlocked = isBlocked;
        LimitBadgeText = badgeText;
        HasLimitBadge = hasBadge;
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
