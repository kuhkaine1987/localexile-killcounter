using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using GameServer.Core.Protocol.Instance;
using GameServer.Modding;
using KillCounter.Shared;
using LocalExile.Client.ServerBridge.Lite;
using static Program;

namespace KillCounter.Server;

/// <summary>
/// Server half of the dual-side Kill Counter mod (zero <c>rawAccess</c>).
/// In maps, injects <c>map_device_type</c> (16287 / 0x3f9f) = <see cref="PrisonWaygateDeviceType"/>
/// so the stock client displays the native Prison Waygate kill-counter HUD regardless of which map device is placed.
/// In hideouts (and maps entered while disabled then toggled ON mid-map), drives the LECE client's native-styled
/// kill-counter panel from <see cref="MtxStatisticTracking.MapDeviceEntries"/>.
/// </summary>
public sealed class KillCounterMod : IMod, IDisposable
{
    const string ModId = "killcounter";
    const ushort MapDeviceTypeStatId = 16287; // 0x3f9f: map_device_type
    const int PrisonWaygateDeviceType = 62;   // MapDevices.dat row 62: PrisonHallwayMapDeviceTiny (style 2)
    const byte HostRulesetId = LiteWireCodec.DefaultHostRulesetId; // 0xA0
    const long TickPushIntervalMs = 250;
    const int MaxPanelRows = 6;
    const int MaxTrackedRuns = 64;
    const int MaxCountedMonstersPerRun = 200_000;

    readonly record struct RunKey(Guid Run, ushort Area, ulong Instance)
    {
        public bool IsEmpty => Run == Guid.Empty && Area == 0 && Instance == 0;
        public static RunKey ForRun(Guid run) => new(run, 0, 0);
        public static RunKey ForInstance(ushort area, ulong instance) => new(Guid.Empty, area, instance);
    }

    sealed class RunKillTracker
    {
        public readonly Lock Lock = new();
        public readonly Dictionary<string, ulong[]> ByCharacter = new(StringComparer.OrdinalIgnoreCase);
        public readonly HashSet<uint> CountedMonsters = [];
        public long LastTouchedMs = Environment.TickCount64;
    }

    sealed record ModChoices(
        bool Enabled = true,
        bool ShowInMaps = true,
        bool ShowInHideout = true,
        bool ShowHudToggleButton = true);

    sealed record PlayerPrefs(bool Enabled, bool ShowInMaps, bool ShowInHideout);

    sealed class PlayerHudState
    {
        public bool EnteredMapWithNativeKillBoard;
        public bool CustomPanelActive;
        public long LastTickPushMs;
        public string LastRowsSignature = "";
        public string LastNativeSignature = "";
    }

    readonly ConcurrentDictionary<string, PlayerPrefs> _prefsByAccount = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, (ushort Area, bool HasKillBoard)> _pendingAreaKillBoard = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<string, byte> _leceAccounts = new(StringComparer.OrdinalIgnoreCase);
    readonly ConcurrentDictionary<ushort, bool> _mapAreaCache = new();
    readonly ConcurrentDictionary<RunKey, RunKillTracker> _runs = new();
    readonly ConditionalWeakTable<Player, PlayerHudState> _playerStates = new();
    PlayerPrefs _defaults = new(true, true, true);
    ServerBridgeLite<Player>? _bridge;
    string _owner = ModId;

    public void Load(IModContext mod)
    {
        _owner = mod.Manifest.Id;
        var choices = mod.Settings<ModChoices>();
        _defaults = new PlayerPrefs(choices.Enabled, choices.ShowInMaps, choices.ShowInHideout);

        var bridge = ServerBridgeLite.Create<Player>(
            channel: ModId,
            sendFullPacketAsync: static (player, packet, log) => Program.Send(player, packet, log),
            clientModId: ModId,
            isClientClosed: static player => player.Closed || player.LeavingArea,
            getConnectionKey: static player => $"{player.Connection.Remote}#{player.Id}",
            sendChatReplyAsync: static (player, text) =>
                player.Commands is { } commands ? commands.Reply(text) : Task.CompletedTask,
            onError: (where, ex) => Console.WriteLine($"[{_owner}] bridge {where} failed: {ex.Message}"));

        _bridge = bridge;

        bridge.OnPluginReady(async (player, _, _) =>
        {
            _leceAccounts[AccountKey(player)] = 1;
            var prefs = GetPrefs(player);
            await SendStateSyncAsync(player, prefs).ConfigureAwait(false);
        });

        bridge.On<KillCounterPrefsMessage>(async (player, msg) =>
        {
            string key = AccountKey(player);
            _leceAccounts[key] = 1;
            var updated = new PlayerPrefs(msg.Enabled, msg.ShowInMaps, msg.ShowInHideout);
            _prefsByAccount[key] = updated;
            await ApplyAndSyncAsync(player, updated).ConfigureAwait(false);
        });

        global::Client.OnRuleset(_owner, HostRulesetId, async (channel, innerPayload) =>
        {
            byte[] fullPacket = LiteWireCodec.EncodeFullRulesetPacket(
                LiteWireCodec.ClientRulesetOpcode,
                HostRulesetId,
                innerPayload.Span);
            return await bridge.TryHandleRulesetActionAsync(channel.Player, fullPacket).ConfigureAwait(false);
        });

        global::Client.OnCommand(_owner, async (channel, line) =>
            await bridge.TryHandleChatCommandAsync(channel.Player, line).ConfigureAwait(false));

        GameHooks.AreaStatsComposed.Add(_owner, OnAreaStatsComposed);
        GameEvents.Kill.Add(_owner, OnKill);
        GameEvents.ClientReady.Add(_owner, OnClientReady);
        GameEvents.AreaTick.Add(_owner, GameEvents.Always(OnAreaTick));
        GameEvents.PlayerLeaving.Add(_owner, OnPlayerLeaving);

        GameEvents.Command(
            _owner,
            "killcounter",
            "/killcounter [on|off|maps|hideout|status] (toggle Kill Counter)",
            OnCommand);
    }

    public void Dispose()
    {
        _bridge?.Dispose();
        _bridge = null;
        _prefsByAccount.Clear();
        _pendingAreaKillBoard.Clear();
        _leceAccounts.Clear();
        _runs.Clear();
        _mapAreaCache.Clear();
    }

    PlayerPrefs GetPrefs(string character)
    {
        string key = AccountKey(character);
        return _prefsByAccount.TryGetValue(key, out var prefs) ? prefs : _defaults;
    }

    PlayerPrefs GetPrefs(Player player) =>
        _prefsByAccount.TryGetValue(AccountKey(player), out var prefs) ? prefs : _defaults;

    PlayerHudState GetState(Player player) =>
        _playerStates.GetValue(player, static _ => new PlayerHudState());

    static string AccountKey(Player player) =>
        player.Character.Account is { Length: > 0 } acct ? acct : CharacterName(player);

    static string AccountKey(string character) =>
        CharacterSaves.AccountOf(character) is { Length: > 0 } acct ? acct : character;

    static bool IsKillBoardDeviceType(int deviceType) =>
        deviceType is 24 or 47 or 62 or 63 or 64;

    bool IsMapAreaCached(ushort areaHash) =>
        _mapAreaCache.GetOrAdd(areaHash, static h => Game.MapDevices.IsMapArea(h));

    bool IsMapOrHideout(ushort areaHash, bool hasMapRun, out bool isMap, out bool isHideout)
    {
        isMap = hasMapRun || IsMapAreaCached(areaHash);
        isHideout = !isMap && HideoutCatalog.ByArea(areaHash) is not null;
        return isMap || isHideout;
    }

    RunKey ActiveRunKey(Player player)
    {
        if (IsMapAreaCached(player.Layout.Hash) || Game.MapRunOf(player) is not null)
        {
            if (MapDevice.ForInstance(player) is { } map)
                return RunKey.ForRun(map.Run);
            return player.InstanceNumber != 0 ? RunKey.ForInstance(player.Layout.Hash, player.InstanceNumber) : default;
        }

        if (MapDevice.AtEntrance(player.Layout.Hash, player.InstanceNumber) is { PortalsLeft: > 0 } shared)
            return RunKey.ForRun(shared.Run);

        if (MapDevice.OpenOf(CharacterName(player)) is { PortalsLeft: > 0 } own
            && (own.Entrance ?? own.ReturnTo) is { } at
            && at.Area == player.Layout.Hash && at.Instance == player.InstanceNumber)
            return RunKey.ForRun(own.Run);

        return default;
    }

    RunKillTracker GetOrAddRun(RunKey key)
    {
        if (_runs.TryGetValue(key, out var existing)) return existing;
        if (_runs.Count >= MaxTrackedRuns) PruneOldRuns();
        return _runs.GetOrAdd(key, static _ => new RunKillTracker());
    }

    void PruneOldRuns()
    {
        foreach (var pair in _runs.OrderBy(static p => Volatile.Read(ref p.Value.LastTouchedMs)).Take(_runs.Count / 2))
            _runs.TryRemove(pair.Key, out _);
    }

    void OnKill(KillContext kill)
    {
        var player = kill.Player;
        if (!Game.CurrentGameWork || player.Closed || player.LeavingArea) return;

        int rarity = (int)kill.Monster.Rarity;
        if ((uint)rarity >= 4) return;

        if (Game.MapRunOf(player) is null && !IsMapAreaCached(player.Layout.Hash))
            return;

        var key = ActiveRunKey(player);
        if (key.IsEmpty) return;

        var run = GetOrAddRun(key);
        string character = CharacterName(player);
        long now = Environment.TickCount64;
        lock (run.Lock)
        {
            if (kill.Monster.ObjectId == 0
                || run.CountedMonsters.Count >= MaxCountedMonstersPerRun
                || run.CountedMonsters.Add(kill.Monster.ObjectId))
            {
                if (!run.ByCharacter.TryGetValue(character, out var counts))
                    run.ByCharacter[character] = counts = new ulong[4];
                counts[rarity] = AddSaturated(counts[rarity], 1);
                Volatile.Write(ref run.LastTouchedMs, now);
            }
        }
    }

    static bool ShouldBeActive(PlayerPrefs prefs, bool isMap, bool isHideout) =>
        prefs.Enabled && ((isMap && prefs.ShowInMaps) || (isHideout && prefs.ShowInHideout));

    void OnAreaStatsComposed(AreaStatsRequest request, Dictionary<uint, int> stats)
    {
        if (!IsMapOrHideout(request.Area, request.Map is not null, out bool isMap, out _))
            return;

        if (!isMap)
            return;

        var prefs = GetPrefs(request.Character);
        bool hasLece = _leceAccounts.ContainsKey(AccountKey(request.Character));
        if (!hasLece && ShouldBeActive(prefs, isMap: true, isHideout: false))
            stats[MapDeviceTypeStatId] = PrisonWaygateDeviceType;

        bool hasKillBoard = stats.TryGetValue(MapDeviceTypeStatId, out int dt) && IsKillBoardDeviceType(dt);
        _pendingAreaKillBoard[request.Character] = (request.Area, hasKillBoard);
    }

    async Task OnClientReady(Player player)
    {
        if (player.Closed || player.LeavingArea) return;

        bool isRelevant = IsMapOrHideout(player.Layout.Hash, Game.MapRunOf(player) is not null, out bool isMap, out _);
        string charName = CharacterName(player);
        bool hadPending = _pendingAreaKillBoard.TryRemove(charName, out var pending)
            && pending.Area == player.Layout.Hash;

        bool enteredMapWithNative = isMap && (
            (hadPending && pending.HasKillBoard) ||
            IsKillBoardDeviceType(OriginalMapDeviceType(player, isMap: true, isHideout: false)));

        var state = GetState(player);
        state.EnteredMapWithNativeKillBoard = enteredMapWithNative;
        state.CustomPanelActive = false;
        state.LastRowsSignature = "";
        state.LastNativeSignature = "";
        state.LastTickPushMs = 0;

        var prefs = GetPrefs(player);
        if (isRelevant)
            await ApplyAndSyncAsync(player, prefs).ConfigureAwait(false);
        else
            await SendStateSyncAsync(player, prefs).ConfigureAwait(false);
    }

    async Task OnAreaTick(Player player, double _)
    {
        if (!Game.CurrentGameWork || player.Closed || player.LeavingArea || !player.Connection.PlayerSent)
            return;

        if (!_playerStates.TryGetValue(player, out var state)
            || (!state.CustomPanelActive && !state.EnteredMapWithNativeKillBoard))
            return;

        long now = Environment.TickCount64;
        if (now - Volatile.Read(ref state.LastTickPushMs) < TickPushIntervalMs)
            return;

        Volatile.Write(ref state.LastTickPushMs, now);

        var rows = BuildAggregatedRows(player);
        string sig = RowsSignature(rows);

        if (state.CustomPanelActive)
        {
            if (sig == state.LastRowsSignature)
                return;

            state.LastRowsSignature = sig;
            if (_bridge is not { } bridge)
                return;

            var prefs = GetPrefs(player);
            await bridge.TrySendAsync(
                player,
                new KillCounterStateSyncMessage(prefs.Enabled, prefs.ShowInMaps, prefs.ShowInHideout, true, true, rows))
                .ConfigureAwait(false);
        }
        else if (state.EnteredMapWithNativeKillBoard)
        {
            var prefs = GetPrefs(player);
            if (!ShouldBeActive(prefs, isMap: true, isHideout: false) || sig == state.LastNativeSignature)
                return;

            state.LastNativeSignature = sig;
            var entries = ToWireEntries(rows);
            await Send(
                player,
                InstanceEntities.MapDeviceStatsReply(entries),
                $"0x0091 kill counter update: {entries.Count} row(s)").ConfigureAwait(false);
        }
    }

    Task OnPlayerLeaving(Player player, string reason)
    {
        _bridge?.Remove(player);
        _pendingAreaKillBoard.TryRemove(CharacterName(player), out _);
        return Task.CompletedTask;
    }

    static int OriginalMapDeviceType(Player player, bool isMap, bool isHideout)
    {
        if (isMap)
            return Game.MapRunOf(player)?.MapDeviceType ?? MapDevice.ForInstance(player)?.MapDeviceType ?? 1;

        if (isHideout)
        {
            lock (player.HideoutDoodads)
            {
                foreach (var (_, doodad) in player.HideoutDoodads)
                {
                    if (HideoutCatalog.IsPlaced(doodad))
                        return HideoutCatalog.MapDeviceType(doodad.Hash, doodad.Variation);
                }
            }
        }

        return 1;
    }

    async Task ApplyAndSyncAsync(Player player, PlayerPrefs prefs)
    {
        if (player.Closed || player.LeavingArea) return;

        bool isRelevant = IsMapOrHideout(player.Layout.Hash, Game.MapRunOf(player) is not null, out bool isMap, out bool isHideout);
        bool activeHere = isRelevant && ShouldBeActive(prefs, isMap, isHideout);
        var state = GetState(player);
        bool useNative = isMap && state.EnteredMapWithNativeKillBoard;

        if (useNative)
        {
            int targetType = activeHere ? PrisonWaygateDeviceType : OriginalMapDeviceType(player, isMap: true, isHideout: false);
            await Send(
                player,
                InstanceProtocol.AreaStatUpdate(MapDeviceTypeStatId, targetType),
                $"0x019e map_device_type={targetType} (kill counter {(activeHere ? "ON" : "OFF")})").ConfigureAwait(false);

            var rows = BuildAggregatedRows(player);
            state.LastNativeSignature = RowsSignature(rows);
            Volatile.Write(ref state.LastTickPushMs, Environment.TickCount64);
            var entries = ToWireEntries(rows);
            await Send(
                player,
                InstanceEntities.MapDeviceStatsReply(entries),
                $"0x0091 kill counter sync: {entries.Count} row(s)").ConfigureAwait(false);
        }

        await SendStateSyncAsync(player, prefs, isRelevant, isMap, activeHere, useNative).ConfigureAwait(false);
    }

    async Task SendStateSyncAsync(Player player, PlayerPrefs prefs)
    {
        bool isRelevant = IsMapOrHideout(player.Layout.Hash, Game.MapRunOf(player) is not null, out bool isMap, out bool isHideout);
        bool activeHere = isRelevant && ShouldBeActive(prefs, isMap, isHideout);
        bool useNative = isMap && GetState(player).EnteredMapWithNativeKillBoard;
        await SendStateSyncAsync(player, prefs, isRelevant, isMap, activeHere, useNative).ConfigureAwait(false);
    }

    async Task SendStateSyncAsync(
        Player player,
        PlayerPrefs prefs,
        bool isRelevant,
        bool isMap,
        bool activeHere,
        bool useNative)
    {
        if (player.Closed || player.LeavingArea) return;

        var state = GetState(player);
        bool showCustom = isRelevant && activeHere && !useNative;
        bool showCustomToggleButton = isRelevant && ((isMap && prefs.ShowInMaps) || (!isMap && prefs.ShowInHideout)) && !(useNative && activeHere);
        KillCounterRow[] rows = showCustom ? BuildAggregatedRows(player) : [];

        state.CustomPanelActive = showCustom;
        state.LastRowsSignature = showCustom ? RowsSignature(rows) : "";
        Volatile.Write(ref state.LastTickPushMs, Environment.TickCount64);

        if (_bridge is null) return;

        await _bridge.TrySendAsync(
            player,
            new KillCounterStateSyncMessage(prefs.Enabled, prefs.ShowInMaps, prefs.ShowInHideout, showCustom, showCustomToggleButton, rows))
            .ConfigureAwait(false);
    }

    KillCounterRow[] BuildAggregatedRows(Player player)
    {
        string viewer = CharacterName(player);
        Dictionary<string, (ulong N, ulong M, ulong R, ulong U)> totals = new(StringComparer.OrdinalIgnoreCase);

        var entries = MtxStatisticTracking.MapDeviceEntries(player);
        foreach (var entry in entries)
        {
            if (entry.Normal == 0 && entry.Magic == 0 && entry.Rare == 0 && entry.Unique == 0)
                continue;

            if (totals.TryGetValue(entry.Name, out var acc))
            {
                totals[entry.Name] = (
                    AddSaturated(acc.N, entry.Normal),
                    AddSaturated(acc.M, entry.Magic),
                    AddSaturated(acc.R, entry.Rare),
                    AddSaturated(acc.U, entry.Unique));
            }
            else
            {
                totals[entry.Name] = (entry.Normal, entry.Magic, entry.Rare, entry.Unique);
            }
        }

        var key = ActiveRunKey(player);
        if (!key.IsEmpty && _runs.TryGetValue(key, out var run))
        {
            lock (run.Lock)
            {
                foreach (var (name, counts) in run.ByCharacter)
                {
                    if (counts[0] == 0 && counts[1] == 0 && counts[2] == 0 && counts[3] == 0)
                        continue;

                    if (totals.TryGetValue(name, out var acc))
                    {
                        totals[name] = (
                            Math.Max(acc.N, counts[0]),
                            Math.Max(acc.M, counts[1]),
                            Math.Max(acc.R, counts[2]),
                            Math.Max(acc.U, counts[3]));
                    }
                    else
                    {
                        totals[name] = (counts[0], counts[1], counts[2], counts[3]);
                    }
                }
            }
        }

        if (totals.Count == 0)
            return [new KillCounterRow(viewer, 0, 0, 0, 0)];

        List<string> order = [.. totals.Keys];
        order.Sort((a, b) =>
        {
            bool aViewer = string.Equals(a, viewer, StringComparison.OrdinalIgnoreCase);
            bool bViewer = string.Equals(b, viewer, StringComparison.OrdinalIgnoreCase);
            if (aViewer != bViewer) return aViewer ? -1 : 1;
            return StringComparer.OrdinalIgnoreCase.Compare(a, b);
        });

        int count = Math.Min(order.Count, MaxPanelRows);
        var rows = new KillCounterRow[count];
        for (int i = 0; i < count; i++)
        {
            string name = order[i];
            var (n, m, r, u) = totals[name];
            rows[i] = new KillCounterRow(
                name,
                (uint)Math.Min(n, uint.MaxValue),
                (uint)Math.Min(m, uint.MaxValue),
                (uint)Math.Min(r, uint.MaxValue),
                (uint)Math.Min(u, uint.MaxValue));
        }

        return rows;
    }

    static List<InstanceEntities.MapDeviceStatEntry> ToWireEntries(KillCounterRow[] rows)
    {
        var entries = new List<InstanceEntities.MapDeviceStatEntry>(rows.Length);
        foreach (var row in rows)
        {
            ulong normal = row.Normal, magic = row.Magic, rare = row.Rare, unique = row.Unique;
            if (normal == 0 && magic == 0 && rare == 0 && unique == 0)
            {
                entries.Add(new(row.Name, 0, 0, 0, 0));
                continue;
            }

            while (normal != 0 || magic != 0 || rare != 0 || unique != 0)
            {
                ushort n = (ushort)Math.Min(normal, ushort.MaxValue);
                ushort m = (ushort)Math.Min(magic, ushort.MaxValue);
                ushort r = (ushort)Math.Min(rare, ushort.MaxValue);
                ushort u = (ushort)Math.Min(unique, ushort.MaxValue);
                entries.Add(new(row.Name, n, m, r, u));
                normal -= n; magic -= m; rare -= r; unique -= u;
            }
        }

        return entries;
    }

    static ulong AddSaturated(ulong current, ulong amount) =>
        amount > ulong.MaxValue - current ? ulong.MaxValue : current + amount;

    static string RowsSignature(KillCounterRow[] rows)
    {
        if (rows.Length == 0) return "";
        if (rows.Length == 1)
        {
            var r = rows[0];
            return $"{r.Name}:{r.Normal},{r.Magic},{r.Rare},{r.Unique}";
        }

        return string.Join("|", rows.Select(static r => $"{r.Name}:{r.Normal},{r.Magic},{r.Rare},{r.Unique}"));
    }

    async Task OnCommand(Player player, string[] args)
    {
        var current = GetPrefs(player);
        string verb = args.Length > 0 ? args[0].Trim().ToLowerInvariant() : "toggle";
        PlayerPrefs next;
        string note;

        switch (verb)
        {
            case "on":
            case "enable":
                next = current with { Enabled = true };
                note = "enabled";
                break;
            case "off":
            case "disable":
                next = current with { Enabled = false };
                note = "disabled";
                break;
            case "maps":
                next = current with { ShowInMaps = !current.ShowInMaps };
                note = $"maps={(next.ShowInMaps ? "ON" : "OFF")}";
                break;
            case "hideout":
                next = current with { ShowInHideout = !current.ShowInHideout };
                note = $"hideout={(next.ShowInHideout ? "ON" : "OFF")}";
                break;
            case "status":
                player.Commands?.Reply($"Kill Counter: {(current.Enabled ? "ON" : "OFF")} (maps={(current.ShowInMaps ? "ON" : "OFF")}, hideout={(current.ShowInHideout ? "ON" : "OFF")})");
                return;
            case "toggle":
            default:
                next = current with { Enabled = !current.Enabled };
                note = next.Enabled ? "enabled" : "disabled";
                break;
        }

        _prefsByAccount[AccountKey(player)] = next;
        await ApplyAndSyncAsync(player, next).ConfigureAwait(false);
        player.Commands?.Reply($"Kill Counter {note} (maps={(next.ShowInMaps ? "ON" : "OFF")}, hideout={(next.ShowInHideout ? "ON" : "OFF")}).");
    }
}
