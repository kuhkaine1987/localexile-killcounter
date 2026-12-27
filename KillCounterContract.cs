namespace KillCounter.Shared;

/// <summary>Client → Server preference update sent on LECE handshake and whenever toggled/changed.</summary>
public sealed record KillCounterPrefsMessage(bool Enabled, bool ShowInMaps, bool ShowInHideout);

/// <summary>Per-character aggregated kill counts for the current map run.</summary>
public sealed record KillCounterRow(string Name, uint Normal, uint Magic, uint Rare, uint Unique);

/// <summary>Server → Client state sync driving native map widget fallback and the LECE hideout panel.</summary>
public sealed record KillCounterStateSyncMessage(
    bool Enabled,
    bool ShowInMaps,
    bool ShowInHideout,
    bool ShowCustomPanel,
    bool ShowCustomToggleButton,
    IReadOnlyList<KillCounterRow> Rows);
