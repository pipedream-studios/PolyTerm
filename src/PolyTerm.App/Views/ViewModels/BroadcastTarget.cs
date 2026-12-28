using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using PolyTerm.Engine;

namespace PolyTerm.App.ViewModels;

/// <summary>Which sessions broadcast input goes to (issue #725): every open terminal, or one tab group's. UI thread only.</summary>
public sealed partial class BroadcastTarget : TabScope
{
    private readonly ISessionManager _sessions;

    internal BroadcastTarget(ObservableCollection<SessionTabViewModel> tabs, TabGroups groups, ISessionManager sessions)
        : base(tabs, groups)
    {
        _sessions = sessions;
        Watch();
    }

    /// <summary>How many sessions input would reach now.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CountText))]
    private int _count;

    public string CountText => Count switch
    {
        0 => "No sessions",
        1 => "1 session",
        var n => $"{n} sessions",
    };

    /// <summary>The command box's hint.</summary>
    public string Hint => Selected?.Group is { } group
        ? $"Type to broadcast to group {group.Name}…"
        : "Type to broadcast to all terminals except serial…";

    /// <summary>The sessions input goes to if sent now, worked out afresh. Send to these straight away; don't keep them.</summary>
    internal IReadOnlyList<Guid> Sessions() =>
    [
        .. Tabs.Where(t => Covers(t) && t.Terminal is not null && _sessions.AcceptsBroadcast(t.SessionId))
            .Select(t => t.SessionId),
    ];

    private protected override void Recount() => Count = Sessions().Count;

    private protected override void OnSelectedGroupChanged() => OnPropertyChanged(nameof(Hint));

    // A session that ends, or loses its connection and gets it back, starts or stops counting.
    private protected override void OnTabChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SessionTabViewModel.IsEnded) or nameof(SessionTabViewModel.IsConnected)
            or nameof(SessionTabViewModel.Terminal))
            Recount();
    }
}
