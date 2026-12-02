using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SpireCodex.Core;
using SpireCodex.Producer;

namespace SpireCodex.Replay;

public static class ReplayRecorder
{
    private static ReplayJournal? _journal;
    private static string? _seed;
    private static Snapshot? _lastInRun;
    private static List<ReplayLine>? _deckSnapshot;
    private static int _deckCount = -1;
    private static int _deckSig;
    private static volatile bool _deckDirty;
    private static List<DeckRemap.Entry>? _deckKeys;
    private static WeakReference<object>? _deckFirst;

    private static string? _shopSig;

    private static int _floor = -1;
    private static int _act = -1;

    public static void NoteFloor(int floor, int act)
    {
        if (floor >= 0) _floor = floor;
        if (act > 0) _act = act;
    }
    private static int _decisionId;
    private static readonly object Gate = new();

    public static string Dir { get; } = Path.Combine(
        global::SpireCodex.Core.DataDir.Root, "replays");

    public static bool Active => _journal != null;

    public static string? CurrentPath => _journal?.Path;

    // ---- Cairn Playback replays -------------------------------------------------------
    //
    // HoldsReplay: while Cairn Playback drives a run (PlaybackLink), its journal goes to
    // replays/replaying/, not replays/, with header `replayed: true`, and competitive mode is not
    // started for it. If the replay hands the run over (the player takes over), a `handed_off` row
    // is written, the journal goes on as the player plays, and when it ends it moves into replays/:
    // one journal of the whole branched run, replayable from its start, because every line before
    // the hand-off was written from the live game exactly as for a played run. A replay that ends
    // without a hand-off leaves nothing: its held journal is deleted. Neither kind is uploaded (the
    // replayed run does not save, so it has no .run file for ReplayUploader to pair it with).
    //
    // Why not copy the replayed recording's lines into a new journal at the hand-off, as Cairn
    // Recorder copies a tape's records: the journal's card `c` ids, decision ids and creature slots
    // are bound to live objects by this mod's own counters, which a copied prefix would not set up,
    // and a tape has no journal lines to copy at all.
    private static string HeldDir => Path.Combine(Dir, "replaying");
    private static bool _heldForReplay;
    private static bool _handedOff;

    public static bool HoldsReplay => _journal != null && _heldForReplay;

    private static void OnHandedOff(string sourcePath, int lastRecord, string reason)
    {
        try
        {
            lock (Gate)
            {
                if (_journal == null || !_heldForReplay) return;
                _handedOff = true;
            }
            Line("handed_off")
                ?.Set("source", Path.GetFileName(sourcePath))
                .Set("last_record", lastRecord)
                .Set("reason", reason)
                .Set("wall_clock", DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                .Emit();
            MainFile.Logger.Info($"replay: the replay handed the run over ({reason}); its journal is kept");
        }
        catch (Exception e)
        {
            MainFile.Logger.Info($"replay: hand-off failed: {e.Message}");
        }
    }

    // After a held journal is closed: into replays/ when the run was handed over, else deleted.
    private static void SettleHeld(string path, bool keep)
    {
        try
        {
            if (!keep)
            {
                File.Delete(path);
                return;
            }
            var target = Path.Combine(Dir, Path.GetFileName(path));
            for (var i = 2; File.Exists(target); i++)
                target = Path.Combine(Dir, $"{Path.GetFileNameWithoutExtension(path)}_{i}.jsonl");
            File.Move(path, target);
            MainFile.Logger.Info($"replay: kept the handed-over run as {Path.GetFileName(target)}");
        }
        catch (Exception e)
        {
            MainFile.Logger.Info($"replay: could not settle held journal {Path.GetFileName(path)}: {e.Message}");
        }
    }

    // Held journals left by a crash or a quit mid-replay: kept (and then recovered as interrupted)
    // when they had been handed over, else deleted.
    private static void SettleLeftoverHeld()
    {
        string[] files;
        try { files = Directory.Exists(HeldDir) ? Directory.GetFiles(HeldDir, "*.jsonl") : Array.Empty<string>(); }
        catch { return; }
        foreach (var file in files)
        {
            bool handedOff;
            try { handedOff = File.ReadAllText(file).Contains("\"t\":\"handed_off\"", StringComparison.Ordinal); }
            catch { continue; }
            SettleHeld(file, handedOff);
        }
    }

    public static void Start()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            SettleLeftoverHeld();
            RecoverAbandoned();
            ReplayUploader.PruneOld();
        }
        catch (Exception e)
        {
            MainFile.Logger.Info($"replay: start failed: {e.Message}");
        }
    }

    public static void NoteRun(Snapshot snapshot)
    {
        try
        {
            if (!SpireCodexConfig.RecordReplays) { StopIfRunning("disabled"); return; }

            var seed = snapshot.InRun ? snapshot.Seed : null;
            if (seed == _seed)
            {
                if (snapshot.InRun)
                {
                    _lastInRun = snapshot;
                    // Same run, possibly reloaded in process into a new RunState object.
                    if (Core.Sts2Access.LiveRunState is { } live
                        && (_runState == null || !_runState.TryGetTarget(out var known) || !ReferenceEquals(known, live)))
                        _runState = new WeakReference<object>(live);
                    RefreshDeckIfChanged(snapshot);
                    RefreshPeerDecks();
                    RecordShopIfChanged(snapshot);
                }
                return;
            }

            if (_journal != null)
            {
                var prior = _lastInRun;
                if (prior != null)
                    Finish(prior, ReplayHooks.PlayerDied ? "death"
                        : prior.IsGameOver ? "game_over" : "left_run");
                else StopIfRunning("run_changed");
            }

            _seed = seed;
            Competitive.EndRun();
            _lastInRun = null;
            _deckSnapshot = null;
            _deckCount = -1;
            _deckSig = 0;
            _deckDirty = false;
            _deckKeys = null;
            _deckFirst = null;
            _peerDecks.Clear();
            _peerDeckSigs.Clear();
            _peerShopSigs.Clear();
            _localSlot = null;
            if (string.IsNullOrEmpty(seed)) return;
            _lastInRun = snapshot;

            CardInstances.Reset();
            ReplayHooks.ResetRun();
            _floor = -1;
            _act = -1;
            Interlocked.Exchange(ref _decisionId, 0);
            _deckSnapshot = null;
            _deckCount = -1;
            _deckSig = 0;
            _deckDirty = false;

            var runState = Core.Sts2Access.LiveRunState;
            _runState = runState == null ? null : new WeakReference<object>(runState);
            var runSeed = Reflect.GetString(Reflect.GetMember(runState, "Rng"), "StringSeed");
            var startTime = RunStartTime();
            if (runSeed == null || startTime == 0)
            {
                MainFile.Logger.Info(
                    $"replay: RUN IDENTITY INCOMPLETE (seed={runSeed ?? "?"}, start_time={startTime}); "
                    + "uploads will be rejected until this is fixed");
                runSeed ??= seed!;
                if (startTime == 0) startTime = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            }

            // A Cairn Playback replay is journalled aside (HeldDir) and kept only if it hands the
            // run over to the player; see HoldsReplay.
            var replaying = PlaybackLink.IsReplaying(OnHandedOff);
            var journal = ReplayJournal.Open(replaying ? HeldDir : Dir, runSeed, startTime);
            if (journal == null) return;

            CardInstances.ResumeFrom(journal.LastCardId);
            Interlocked.Exchange(ref _decisionId, journal.LastDecisionId);
            CreatureSlots.ResumeFrom(journal.LastCreatureId);

            lock (Gate)
            {
                _journal = journal;
                _heldForReplay = replaying;
                _handedOff = false;
            }
            ResetFaults();
            var reloads = Reloads();
            if (!replaying)
            {
                Competitive.BeginRun(journal.Path, journal.Resumed, snapshot.TotalFloor, reloads);
                if (Competitive.On && Competitive.RunFlag is not ("late" or "gap"))
                    Api.CompetitiveStart.Send(runSeed, startTime, snapshot.Character, snapshot.GameMode,
                        snapshot.Ascension, snapshot.PlayerCount, snapshot.Modifiers.Count);
            }
            else MainFile.Logger.Info("replay: Cairn Playback is replaying this run; journalling it aside, kept only if the player takes over");
            WriteHeader(snapshot, runSeed, startTime, replaying);

            AttemptId = reloads;
            NoteFloor(snapshot.TotalFloor, snapshot.Act);
            var resumedCombat = ReplayHooks.ResumeCombatIfInFight();
            Competitive.NoteResumedCombat(resumedCombat);
            if (journal.Resumed || reloads > 0)
                Line("resume")
                    ?.Set("reloads", reloads)
                    .Set("combat_id", resumedCombat)
                    .Set("wall_clock", DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                    .Set("run_time", snapshot.RunTime)
                    .Set("hp", snapshot.CurrentHp)
                    .Set("gold", snapshot.Gold)
                    .Set("deck_size", snapshot.DeckSize)
                    .Set("relics", HeldRelics())
                    .Set("potions", PotionBelt())
                    .Set("rng_state", RngState.Read())
                    .Set("unlock_state", UnlockStateRow.Read(Core.Sts2Access.LivePlayer))
                    .Set("players", LocalPlayer.IsCoop ? PlayerRows(PlayersAt.Resume) : null)
                    .Emit();
            // The game's id counters restart on load; write them, since a host's load records no start point.
            if (journal.Resumed || reloads > 0) ReplayHooks.StreamIdsAtResume();
            if (journal.Resumed) EmitDeckRemap(journal);
            RefreshDeckIfChanged(snapshot);
            MainFile.Logger.Info($"replay: recording {Path.GetFileName(journal.Path)}");
        }
        catch (Exception e)
        {
            MainFile.Logger.Info($"replay: NoteRun failed: {e.Message}");
        }
    }

    public static ReplayLine? Line(string kind)
    {
        if (_journal == null) return null;
        var line = new ReplayLine(kind);
        if (_floor >= 0) line.Set("floor", _floor).Set("act", _act > 0 ? _act : 1);
        else if (LiveStateProducer.Latest is { InRun: true } s)
            line.Set("floor", s.TotalFloor).Set("act", s.Act);
        return line;
    }

    public static void Emit(this ReplayLine? line)
    {
        if (line == null) return;
        _journal?.Write(line);
    }

    private static readonly object FaultGate = new();
    private static HashSet<string> _faultsThisFight = new();

    public static void ResetFaults()
    {
        lock (FaultGate) _faultsThisFight = new HashSet<string>();
    }

    public static void Fault(Exception e, [CallerMemberName] string hook = "")
    {
        try
        {
            var error = e.GetType().Name;
            lock (FaultGate)
                if (!_faultsThisFight.Add(hook + "|" + error)) return;
            Line("hook_error")
                ?.Set("hook", hook)
                .Set("error", error)
                .Set("message", e.Message.Length > 200 ? e.Message[..200] : e.Message)
                .Set("at", e.TargetSite == null ? null : $"{e.TargetSite.DeclaringType?.Name}.{e.TargetSite.Name}")
                .Emit();
        }
        catch { }
    }

    public static int NextDecisionId() => Interlocked.Increment(ref _decisionId);

    public static int AttemptId { get; private set; }

    public static string FloorKey => $"{(_act > 0 ? _act : 1)}.{(_floor >= 0 ? _floor : 0)}";

    private static void WriteHeader(Snapshot s, string seed, long startTime, bool replayed)
    {
        Line("header")
            ?.Set("replay_version", 10)
            .Set("run_schema_version", 9)
            .Set("seed", seed)
            .Set("build_id", Core.Sts2Version.Current.Split('+')[0])
            .Set("build_id_full", Core.Sts2Version.Current)
            .Set("mod_version", Api.ModVersion.Current)
            .Set("character", s.Character)
            .Set("ascension", s.Ascension)
            .Set("starting_max_hp", s.MaxHp > 0 ? s.MaxHp : (int?)null)
            .Set("game_mode", s.GameMode?.ToLowerInvariant())
            .Set("modifiers", s.Modifiers)
            .Set("modifier_props", ModifierPropsRow.Read(Reflect.GetMember(Core.Sts2Access.LiveRunState, "Modifiers")))
            .Set("mods", LoadedMods())
            .Set("harmony_owners", HarmonyOwners())
            .Set("full_console", FullConsole())
            .Set("start_time", startTime)
            .Set("platform_type", "steam")
            .Set("player_count", s.PlayerCount)
            .Set("replayed", replayed ? true : (bool?)null)
            .Set("reloads", Reloads())
            .SetFlag("competitive", Competitive.On)
            .Set("competitive_flag", Competitive.On ? Competitive.RunFlag : null)
            .Set("competitive_bracket", Competitive.On
                ? ReplayJournalScan.Bracket(s.GameMode, s.Ascension, s.PlayerCount, s.Modifiers.Count) : null)
            .Set("crash_recoveries", Competitive.Crashes > 0 ? Competitive.Crashes : (int?)null)
            .Set("unexplained_exits", Competitive.Unexplained > 0 ? Competitive.Unexplained : (int?)null)
            .Set("starting_deck", StartingDeck())
            .Set("starting_relics", s.Relics.Select(r => r.Id).ToList())
            .Set("relics", HeldRelics())
            .Set("potions", PotionBelt())
            .Set("rng_state", RngState.Read())
            .Set("unlock_state", UnlockStateRow.Read(Core.Sts2Access.LivePlayer))
            .Set("players", LocalPlayer.IsCoop ? PlayerRows(PlayersAt.Header) : null)
            .Emit();
    }

    private enum PlayersAt { Header, Resume, End }

    // The run state this journal was opened for, so the end row never reads the next run's players.
    private static WeakReference<object>? _runState;

    // v10, co-op only: every player in slot order (RunState.Players), so a replay can set up
    // the teammate as well as the local player. The top-level fields of the header, `resume`
    // and `end` rows stay the local player's, as before.
    //   header `players`: starting_deck, starting_relics, relics, potions, unlock_state
    //   resume `players`: deck, relics, potions (the state the run reloaded into), unlock_state
    //   end `final_players`: final_deck, final_relics (ids), like the end row's own
    private static int? _localSlot;

    private static List<ReplayLine>? PlayerRows(PlayersAt at)
    {
        try
        {
            var state = Core.Sts2Access.LiveRunState;
            if (at == PlayersAt.End && (_runState == null || !_runState.TryGetTarget(out var started)
                                         || !ReferenceEquals(started, state)))
                return EndFallback(at);
            if (Reflect.GetMember(state, "Players")
                    is not System.Collections.IEnumerable players) return EndFallback(at);
            var rows = new List<ReplayLine>();
            if (at != PlayersAt.End) _peerDeckSigs.Clear();
            var slot = 0;
            foreach (var p in players)
            {
                if (p == null) { slot++; continue; }
                var creature = Reflect.GetMember(p, "Creature");
                var deck = LiveDeck(p, out _);
                var relics = HeldRelics(p);
                var relicIds = relics?.Select(r => r.Fields.TryGetValue("id", out var id) ? id : null).ToList();
                // After save and quit the game has already dropped the local net id, and IsLocalPlayer
                // then reads every player as local; the slot seen at the header or resume decides.
                var mine = LocalPlayer.NetId == null && at == PlayersAt.End && _localSlot is { } known
                    ? slot == known
                    : LocalPlayer.IsLocalPlayer(p);
                if (mine && at != PlayersAt.End) _localSlot = slot;
                var row = new ReplayLine("pl")
                    .Set("player_slot", slot)
                    .SetFlag("mine", mine)
                    .Set("character", Core.Ids.Bare(Reflect.GetString(p, "Character")))
                    .Set("hp", (at == PlayersAt.End ? ReplayHooks.HpAtWin(p) : null)
                               ?? Reflect.GetMember(creature, "CurrentHp") as int?)
                    .Set("max_hp", Reflect.GetMember(creature, "MaxHp") as int?)
                    .Set("gold", Reflect.GetMember(p, "Gold") as int?);
                switch (at)
                {
                    // unlock_state: this player's own, not the local player's. Card offers use the
                    // owning player's unlocks, which differ between co-op players.
                    case PlayersAt.Header:
                        row.Set("starting_deck", deck).Set("starting_relics", relicIds)
                            .Set("relics", relics).Set("potions", PotionBelt(p))
                            .Set("unlock_state", UnlockStateRow.Read(p));
                        break;
                    case PlayersAt.Resume:
                        row.Set("deck", deck).Set("relics", relics).Set("potions", PotionBelt(p))
                            .Set("unlock_state", UnlockStateRow.Read(p));
                        break;
                    default:
                        row.Set("final_deck", deck).Set("final_relics", relicIds);
                        break;
                }
                rows.Add(row);
                if (!mine && at != PlayersAt.End)
                {
                    _peerDeckSigs[slot] = PeerDeckSignature(p);
                    _peerDecks[slot] = deck;
                }
                slot++;
            }
            return rows.Count > 0 ? rows : EndFallback(at);
        }
        catch { return EndFallback(at); }
    }

    // The run state can already be gone when the end row is written (the run was left), so
    // the end row falls back to the teammate's last `peer_deck` (no hp, gold or relics then).
    private static readonly Dictionary<int, List<ReplayLine>> _peerDecks = new();

    private static List<ReplayLine>? EndFallback(PlayersAt at)
    {
        if (at != PlayersAt.End || _peerDecks.Count == 0) return null;
        return _peerDecks.OrderBy(kv => kv.Key)
            .Select(kv => new ReplayLine("pl")
                .Set("player_slot", kv.Key)
                .SetFlag("mine", false)
                .Set("final_deck", kv.Value))
            .ToList();
    }

    // v10, co-op only: a `peer_deck` row (player_slot, mine:false, cards as on `deck`) when a
    // teammate's deck changes. Kept apart from `deck`, which stays the local player's deck
    // (save-and-quit remapping reads the last `deck` row).
    private static readonly Dictionary<int, int> _peerDeckSigs = new();

    private static void RefreshPeerDecks()
    {
        if (_journal == null || !LocalPlayer.IsCoop) return;
        try
        {
            if (Reflect.GetMember(Core.Sts2Access.LiveRunState, "Players")
                    is not System.Collections.IEnumerable players) return;
            var slot = 0;
            foreach (var p in players)
            {
                var at = slot++;
                if (p == null || LocalPlayer.IsLocalPlayer(p)) continue;
                var sig = PeerDeckSignature(p);
                if (_peerDeckSigs.TryGetValue(at, out var known) && known == sig) continue;
                _peerDeckSigs[at] = sig;
                var cards = LiveDeck(p, out _);
                _peerDecks[at] = cards;
                Line("peer_deck")
                    ?.Set("player_slot", at)
                    .SetFlag("mine", false)
                    .Set("cards", cards)
                    .Emit();
            }
        }
        catch { }
    }

    private static int PeerDeckSignature(object player)
    {
        var sig = 17;
        if (Reflect.GetMember(Reflect.GetMember(player, "Deck"), "Cards") is not System.Collections.IEnumerable cards)
            return sig;
        foreach (var card in cards)
        {
            if (card == null) continue;
            var enchantment = Reflect.GetMember(card, "Enchantment");
            sig = unchecked(sig * 31 + RuntimeHelpers.GetHashCode(card));
            sig = unchecked(sig * 31 + Reflect.GetInt(card, "CurrentUpgradeLevel", 0));
            sig = unchecked(sig * 31 + (enchantment == null ? 0 : RuntimeHelpers.GetHashCode(enchantment)));
            sig = unchecked(sig * 31 + (enchantment == null ? 0 : Reflect.GetInt(enchantment, "Amount", 0)));
        }
        return sig;
    }

    // `deck` rows are the local player's deck; v10 says so in co-op (mine:true, player_slot).
    private static ReplayLine? LocalDeckLine(List<ReplayLine> cards)
    {
        var line = Line("deck")?.Set("cards", cards);
        if (line == null || !LocalPlayer.IsCoop) return line;
        var me = Core.Sts2Access.LivePlayer;
        return CoopRows.Owner(line, true, true, ReplayHooks.PlayerSlot(me));
    }

    private static List<ReplayLine>? LoadedMods()
    {
        try
        {
            var manager = Core.HookPatcher.FindType("MegaCrit.Sts2.Core.Modding.ModManager");
            var loaded = manager?.GetMethod("GetLoadedMods", System.Type.EmptyTypes)?.Invoke(null, null);
            if (loaded is not System.Collections.IEnumerable mods) return null;
            var rows = new List<ReplayLine>();
            foreach (var mod in mods)
            {
                var manifest = Reflect.GetMember(mod, "manifest");
                rows.Add(new ReplayLine("m")
                    .Set("id", Reflect.GetString(manifest, "id"))
                    .Set("version", Reflect.GetString(manifest, "version"))
                    .SetFlag("affects_gameplay", Reflect.GetBool(manifest, "affectsGameplay", true))
                    .Set("source", Reflect.GetMember(mod, "modSource")?.ToString()?.ToLowerInvariant()));
            }
            return rows;
        }
        catch { return null; }
    }

    private static List<string>? HarmonyOwners()
    {
        try
        {
            return HarmonyLib.Harmony.GetAllPatchedMethods()
                .SelectMany(m => HarmonyLib.Harmony.GetPatchInfo(m)?.Owners
                                 ?? (IEnumerable<string>)System.Array.Empty<string>())
                .Distinct()
                .OrderBy(o => o, System.StringComparer.Ordinal)
                .ToList();
        }
        catch { return null; }
    }

    public static bool? FullConsole()
    {
        try
        {
            var saves = Reflect.GetStatic(
                Core.HookPatcher.FindType("MegaCrit.Sts2.Core.Saves.SaveManager"), "Instance");
            return Reflect.GetMember(Reflect.GetMember(saves, "SettingsSave"), "FullConsole") as bool?;
        }
        catch { return null; }
    }

    private static int Reloads()
    {
        try
        {
            var state = Core.Sts2Access.LiveRunState;
            var mgr = Reflect.GetStatic(
                state?.GetType().Assembly.GetType("MegaCrit.Sts2.Core.Runs.RunManager"), "Instance");
            if (Reflect.GetMember(mgr, "NumReloads") is int pub) return pub;
            if (Reflect.GetMember(mgr, "_numReloads") is int priv) return priv;
        }
        catch { }
        return 0;
    }

    private static void RecordShopIfChanged(Snapshot s)
    {
        if (_journal == null) return;
        if (s.Shop is not { } shop)
        {
            _shopSig = null;
            _peerShopSigs.Clear();
            return;
        }

        RecordPeerShops(s);
        var sig = ShopSignature(shop);
        if (sig == _shopSig) return;
        _shopSig = sig;

        var line = ShopLine("shop", s, shop, s.Gold);
        if (line != null && LocalPlayer.IsCoop)
            CoopRows.Owner(line, true, true, ReplayHooks.PlayerSlot(Core.Sts2Access.LivePlayer));
        line.Emit();
    }

    private static string ShopSignature(ShopInfo shop)
        => string.Join(",",
               shop.Cards.Select(c => $"c{c.Id}:{c.Cost}:{c.Stocked}:{c.OnSale}")
                   .Concat(shop.Relics.Select(r => $"r{r.Id}:{r.Cost}:{r.Stocked}"))
                   .Concat(shop.Potions.Select(p => $"p{p.Id}:{p.Cost}:{p.Stocked}")))
           + $"|{shop.Removal?.Cost}:{shop.Removal?.Stocked}"
           + $"|{string.Join(",", (shop.Blitz ?? new()).Select(b => $"{b.Class}:{b.ModelId}:{b.Amount}:{b.Status}"))}:{shop.BlitzChoicesLeft}";

    private static ReplayLine? ShopLine(string kind, Snapshot s, ShopInfo shop, int gold)
    {
        static List<ReplayLine> Items(List<ShopItemInfo> src) =>
            src.Select((it, i) => new ReplayLine("i")
                .Set("slot", i)
                .Set("id", it.Id)
                .Set("cost", it.Cost)
                .SetFlag("stocked", it.Stocked)
                .SetFlag("sale", it.OnSale)
                .Set("pool", it.Slot))
            .ToList();

        return Line(kind)
            ?.Set("floor", s.TotalFloor)
            .Set("act", s.Act)
            .Set("gold", gold)
            .Set("removal_cost", shop.Removal?.Cost)
            .Set("removal_stocked", shop.Removal?.Stocked)
            .Set("cards", Items(shop.Cards))
            .Set("relics", Items(shop.Relics))
            .Set("potions", Items(shop.Potions))
            .Set("blitz", ShopRows.BlitzOffers(
                (shop.Blitz ?? new()).Select(b => (b.Entry, b.Class, b.Status, b.ModelId, b.Amount)).ToList()))
            .Set("blitz_choices_left", shop.BlitzChoicesLeft);
    }

    // v10, co-op only: a `peer_shop` row, shaped like `shop` plus player_slot and mine:false,
    // whenever a teammate's own merchant inventory changes while this client is at the merchant.
    private static readonly Dictionary<int, string> _peerShopSigs = new();

    private static void RecordPeerShops(Snapshot s)
    {
        if (!LocalPlayer.IsCoop) return;
        try
        {
            var state = Core.Sts2Access.LiveRunState;
            var room = Reflect.GetMember(state, "CurrentRoom");
            if (Reflect.GetMember(state, "Players") is not System.Collections.IEnumerable players) return;
            var slot = 0;
            foreach (var p in players)
            {
                var at = slot++;
                if (p == null || LocalPlayer.IsLocalPlayer(p)) continue;
                if (Core.RoomExport.ReadShopFor(room, p) is not { } shop) continue;
                var sig = ShopSignature(shop);
                if (_peerShopSigs.TryGetValue(at, out var known) && known == sig) continue;
                _peerShopSigs[at] = sig;
                ShopLine("peer_shop", s, shop, Reflect.GetInt(p, "Gold", 0))
                    ?.Set("player_slot", at)
                    .SetFlag("mine", false)
                    .Emit();
            }
        }
        catch { }
    }

    private static long RunStartTime()
    {
        try
        {
            var state = Core.Sts2Access.LiveRunState;
            if (Reflect.GetMember(state, "StartTime") is long direct && direct > 0) return direct;
            var mgr = Reflect.GetStatic(
                state?.GetType().Assembly.GetType("MegaCrit.Sts2.Core.Runs.RunManager"), "Instance");
            if (Reflect.GetMember(mgr, "StartTime") is long pub && pub > 0) return pub;
            if (Reflect.GetMember(mgr, "_startTime") is long priv && priv > 0) return priv;
        }
        catch { }
        return 0;
    }

    private static void EmitDeckRemap(ReplayJournal journal)
    {
        try
        {
            var before = ReplayJournalScan.DeckEntries(journal.DeckLine);
            if (before.Count == 0) return;
            LiveDeck(out var after);
            if (after.Count == 0) return;

            var result = DeckRemap.Align(before, after);
            if (result.Pairs.Count == 0 && result.Ambiguous == 0) return;

            var rows = new List<ReplayLine>();
            foreach (var pair in result.Pairs)
                rows.Add(new ReplayLine("m").Set("from", pair.From).Set("to", pair.To));

            Line("remap")
                ?.Set("cards", rows.Count > 0 ? rows : null)
                .Set("ambiguous", result.Ambiguous > 0 ? result.Ambiguous : (int?)null)
                .SetFlag("exact", result.Exact)
                .Emit();
        }
        catch { }
    }

    private static void RefreshDeckIfChanged(Snapshot s)
    {
        if (_journal == null) return;
        if (DeckWasRenumbered())
        {
            RemapAfterInProcessReload(s);
            return;
        }
        var sig = DeckSignature(s);
        if (!_deckDirty && sig == _deckSig && s.Deck.Count == _deckCount) return;
        _deckDirty = false;
        _deckSig = sig;
        _deckCount = s.Deck.Count;
        _deckSnapshot = LiveDeck(out var keys);
        _deckKeys = keys;
        _deckFirst = NewDeckReference();
        LocalDeckLine(_deckSnapshot).Emit();
    }

    private static bool DeckWasRenumbered()
    {
        try
        {
            if (_deckKeys == null || _deckKeys.Count == 0) return false;
            var live = FirstDeckCard();
            if (live == null) return false;
            if (_deckFirst != null && _deckFirst.TryGetTarget(out var prior))
                return !ReferenceEquals(prior, live);
            return true;
        }
        catch { }
        return false;
    }

    private static WeakReference<object>? NewDeckReference()
    {
        var first = FirstDeckCard();
        return first == null ? null : new WeakReference<object>(first);
    }

    private static object? FirstDeckCard()
    {
        var deck = Reflect.GetMember(Core.Sts2Access.LivePlayer, "Deck");
        if (Reflect.GetMember(deck, "Cards") is not System.Collections.IEnumerable cards)
            return null;
        foreach (var card in cards)
            if (card != null)
                return card;
        return null;
    }

    private static void RemapAfterInProcessReload(Snapshot s)
    {
        var before = _deckKeys;
        if (before == null || before.Count == 0) return;
        var rows = LiveDeck(out var after);
        if (after.Count == 0) return;

        var known = new HashSet<int>();
        foreach (var entry in before) known.Add(entry.C);
        foreach (var entry in after)
            if (known.Contains(entry.C))
            {
                _deckFirst = NewDeckReference();
                return;
            }

        var result = DeckRemap.Align(before, after);
        _deckSnapshot = rows;
        _deckKeys = after;
        _deckFirst = NewDeckReference();
        _deckDirty = false;
        _deckSig = DeckSignature(s);
        _deckCount = after.Count;

        if (result.Pairs.Count > 0 || result.Ambiguous > 0)
        {
            var pairs = new List<ReplayLine>();
            foreach (var pair in result.Pairs)
                pairs.Add(new ReplayLine("m").Set("from", pair.From).Set("to", pair.To));
            Line("remap")
                ?.Set("cards", pairs.Count > 0 ? pairs : null)
                .Set("ambiguous", result.Ambiguous > 0 ? result.Ambiguous : (int?)null)
                .SetFlag("exact", result.Exact)
                .SetFlag("in_process", true)
                .Set("rng_state", RngState.Read())
                .Emit();
        }
        LocalDeckLine(rows).Emit();
    }

    public static void MarkDeckChanged() => _deckDirty = true;

    private static int DeckSignature(Snapshot s)
    {
        var sig = 17;
        foreach (var d in s.Deck)
        {
            sig = unchecked(sig * 31 + (d.Id?.GetHashCode() ?? 0));
            sig = unchecked(sig * 31 + (d.Upgraded ? 1 : 0));
            sig = unchecked(sig * 31 + (d.Enchantment?.GetHashCode() ?? 0));
        }
        return sig;
    }

    private static List<ReplayLine> StartingDeck() => LiveDeck();

    private static List<ReplayLine> LiveDeck() => LiveDeck(out _);

    private static List<ReplayLine> LiveDeck(out List<DeckRemap.Entry> entries)
        => LiveDeck(Core.Sts2Access.LivePlayer, out entries);

    private static List<ReplayLine> LiveDeck(object? player, out List<DeckRemap.Entry> entries)
    {
        var rows = new List<ReplayLine>();
        entries = new List<DeckRemap.Entry>();
        try
        {
            var deck = Reflect.GetMember(player, "Deck");
            if (Reflect.GetMember(deck, "Cards") is not System.Collections.IEnumerable cards)
                return rows;
            foreach (var card in cards)
            {
                if (card == null) continue;
                var enchantment = Reflect.GetMember(card, "Enchantment");
                var instance = CardInstances.Of(card);
                var cardId = Core.Ids.Bare(Reflect.GetString(card, "Id"));
                var up = Reflect.GetInt(card, "CurrentUpgradeLevel", 0);
                var enchantId = enchantment == null
                    ? null : Core.Ids.Bare(Reflect.GetString(enchantment, "Id"));
                var amount = enchantment == null
                    ? 0 : Reflect.GetInt(enchantment, "Amount", 0);
                var addedFloor = Reflect.GetMember(card, "FloorAddedToDeck") is int floor
                    ? floor : (int?)null;
                rows.Add(new ReplayLine("c")
                    .Set("c", instance)
                    .Set("id", cardId)
                    .Set("up", up)
                    .Set("enchantment", enchantId)
                    .Set("amount", enchantment == null ? (int?)null : amount)
                    .Set("added_floor", addedFloor)
                    .Set("state", CardState(card)));
                entries.Add(new DeckRemap.Entry(
                    instance, ReplayJournalScan.Key(cardId, up, enchantId, amount),
                    ReplayJournalScan.Tag(addedFloor)));
            }
        }
        catch { }
        return rows;
    }

    private static List<ReplayLine>? HeldRelics() => HeldRelics(Core.Sts2Access.LivePlayer);

    private static List<ReplayLine>? HeldRelics(object? player)
    {
        try
        {
            if (Reflect.GetMember(player, "Relics") is not System.Collections.IEnumerable relics)
                return null;
            var rows = new List<ReplayLine>();
            foreach (var relic in relics)
            {
                if (relic == null) continue;
                rows.Add(new ReplayLine("r")
                    .Set("id", Core.Ids.Bare(Reflect.GetString(relic, "Id")))
                    .Set("state", RelicState(relic)));
            }
            return rows;
        }
        catch { return null; }
    }

    private static ReplayLine? RelicState(object relic)
    {
        var props = SavedPropertiesOf(relic.GetType());
        if (props.Length == 0) return null;
        ReplayLine? row = null;
        foreach (var p in props)
        {
            object? value;
            try { value = StateValue(p.GetValue(relic)); }
            catch { continue; }
            if (value == null) continue;
            if (value is false && p.DeclaringType?.Name == "RelicModel") continue;
            (row ??= new ReplayLine("state", props.Length)).Set(Snake(p.Name), value);
        }
        return row;
    }

    private static object? StateValue(object? value) => value switch
    {
        null => null,
        string or bool or int or long or decimal or double or float => value,
        System.Collections.IEnumerable list => list.Cast<object?>()
            .Select(StateValue).OfType<string>().ToList(),
        _ when value.GetType().Name == "ModelId" => Core.Ids.Bare(value.ToString()),
        _ => Core.Ids.Bare(Reflect.GetString(value, "Id")) ?? value.ToString(),
    };

    private static List<ReplayLine>? PotionBelt() => PotionBelt(Core.Sts2Access.LivePlayer);

    private static List<ReplayLine>? PotionBelt(object? player)
    {
        try
        {
            if (Reflect.GetMember(player, "PotionSlots") is not System.Collections.IEnumerable slots)
                return null;
            var rows = new List<ReplayLine>();
            var slot = 0;
            foreach (var potion in slots)
            {
                rows.Add(new ReplayLine("p")
                    .Set("slot", slot++)
                    .Set("id", potion == null ? null : Core.Ids.Bare(Reflect.GetString(potion, "Id"))));
            }
            return rows;
        }
        catch { return null; }
    }

    private static ReplayLine? CardState(object card)
    {
        var props = SavedPropertiesOf(card.GetType());
        if (props.Length == 0) return null;
        ReplayLine? row = null;
        foreach (var p in props)
        {
            object? value;
            try { value = p.GetValue(card); }
            catch { continue; }
            if (value == null) continue;
            (row ??= new ReplayLine("state", props.Length)).Set(Snake(p.Name), value);
        }
        return row;
    }

    private static readonly Dictionary<Type, System.Reflection.PropertyInfo[]> SavedProps = new();
    private static Type? _savedPropertyAttr;
    private static bool _savedPropertyAttrTried;

    private static System.Reflection.PropertyInfo[] SavedPropertiesOf(Type type)
    {
        lock (SavedProps)
        {
            if (SavedProps.TryGetValue(type, out var known)) return known;
            var found = Array.Empty<System.Reflection.PropertyInfo>();
            try
            {
                if (!_savedPropertyAttrTried)
                {
                    _savedPropertyAttrTried = true;
                    _savedPropertyAttr = HookPatcher.FindType(
                        "MegaCrit.Sts2.Core.Saves.Runs.SavedPropertyAttribute");
                    if (_savedPropertyAttr == null)
                        MainFile.Logger.Info(
                            "replay: SavedPropertyAttribute not found; card state omitted");
                }
                if (_savedPropertyAttr != null)
                {
                    var hits = new List<System.Reflection.PropertyInfo>();
                    foreach (var p in type.GetProperties(
                                 System.Reflection.BindingFlags.Public
                                 | System.Reflection.BindingFlags.NonPublic
                                 | System.Reflection.BindingFlags.Instance))
                    {
                        if (p.GetIndexParameters().Length > 0) continue;
                        if (Attribute.GetCustomAttribute(p, _savedPropertyAttr) == null) continue;
                        hits.Add(p);
                    }
                    hits.Sort((a, b) => string.CompareOrdinal(a.Name, b.Name));
                    found = hits.ToArray();
                }
            }
            catch { }
            SavedProps[type] = found;
            return found;
        }
    }

    private static string Snake(string name)
    {
        var sb = new System.Text.StringBuilder(name.Length + 4);
        for (var i = 0; i < name.Length; i++)
        {
            var ch = name[i];
            if (char.IsUpper(ch))
            {
                if (i > 0) sb.Append('_');
                sb.Append(char.ToLowerInvariant(ch));
            }
            else sb.Append(ch);
        }
        return sb.ToString();
    }

    private static void StopIfRunning(string reason)
    {
        ReplayJournal? journal;
        bool held, keep;
        lock (Gate)
        {
            journal = _journal;
            _journal = null;
            (held, keep) = (_heldForReplay, _handedOff);
            _heldForReplay = _handedOff = false;
        }
        _seed = null;
        if (journal == null) return;

        _journal = journal;
        ReplayHooks.CloseOpenDecision();
        _journal = null;

        var terminal = new ReplayLine("end").Set("terminal_reason", reason);
        _ = Task.Run(async () =>
        {
            await journal.CloseAsync(terminal).ConfigureAwait(false);
            journal.Dispose();
            if (held) SettleHeld(journal.Path, keep);
        });
    }

    public static void Finish(Snapshot s, string reason)
    {
        ReplayJournal? journal;
        bool held, keep;
        lock (Gate)
        {
            journal = _journal;
            _journal = null;
            (held, keep) = (_heldForReplay, _handedOff);
            _heldForReplay = _handedOff = false;
        }
        _seed = null;
        if (journal == null) return;

        var terminal = new ReplayLine("end")
            .Set("terminal_reason", reason)
            .Set("run_time", s.RunTime)
            .Set("floors", s.TotalFloor)
            .SetFlag("is_game_over", s.IsGameOver || ReplayHooks.PlayerDied)
            .Set("hp", ReplayHooks.PlayerDied ? 0 : LocalHpAtWin() ?? s.CurrentHp)
            .Set("max_hp", s.MaxHp)
            .Set("final_deck", (object?)_deckSnapshot ?? s.Deck.Select(d => d.Id).ToList())
            .Set("final_relics", s.Relics.Select(r => r.Id).ToList())
            .Set("victory", ReplayHooks.RunWon ? true : (bool?)null)
            // The last in-run snapshot, not LocalPlayer.IsCoop: after save and quit the live state
            // has already left the run (one player or none) when this row is written.
            .Set("final_players", s.PlayerCount > 1 || LocalPlayer.IsCoop ? PlayerRows(PlayersAt.End) : null);

        _ = Task.Run(async () =>
        {
            await journal.CloseAsync(terminal).ConfigureAwait(false);
            journal.Dispose();
            if (held) SettleHeld(journal.Path, keep);
        });
    }

    // The local player's hp when the run was won, before the game killed every player.
    private static int? LocalHpAtWin()
    {
        if (!ReplayHooks.RunWon) return null;
        try
        {
            if (Reflect.GetMember(Core.Sts2Access.LiveRunState, "Players") is not System.Collections.IEnumerable players)
                return null;
            var slot = 0;
            foreach (var p in players)
            {
                var mine = LocalPlayer.NetId == null && _localSlot is { } known
                    ? slot == known : LocalPlayer.IsLocalPlayer(p);
                if (mine) return ReplayHooks.HpAtWin(p);
                slot++;
            }
        }
        catch { }
        return null;
    }

    private static void RecoverAbandoned()
    {
        string[] files;
        try { files = Directory.GetFiles(Dir, "*.jsonl"); }
        catch { return; }

        foreach (var file in files)
        {
            try
            {
                if (HasTerminal(file)) continue;
                if (!EndsWithNewline(file)) File.AppendAllText(file, "\n");
                var last = ReplayJournal.LastSequence(file);
                var open = ReplayJournalScan.OpenCombat(file);
                var exit = ExitOf(file);
                File.AppendAllText(file,
                    "{\"t\":\"end\",\"s\":" + (last + 1) + ",\"terminal_reason\":\"interrupted\"," +
                    "\"capture_status\":\"truncated\",\"exit\":\"" + exit + "\"" +
                    (last >= 0 ? ",\"last_s\":" + last : "") +
                    (open != null ? ",\"open_combat\":" + JsonSerializer.Serialize(open) : "") + "}\n");
                MainFile.Logger.Info($"replay: recovered {Path.GetFileName(file)} (interrupted)");
            }
            catch {  }
        }
    }

    private static string ExitOf(string journal)
    {
        try
        {
            var logs = Path.Combine(Godot.OS.GetUserDataDir(), "logs");
            var log = Directory.GetFiles(logs, "godot2*.log")
                .Select(f => new FileInfo(f))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .FirstOrDefault();
            if (log == null) return "unknown";
            var ended = log.LastWriteTimeUtc;
            var written = File.GetLastWriteTimeUtc(journal);
            if (written > ended.AddMinutes(1) || written < ended.AddMinutes(-30)) return "unknown";

            string tail;
            using (var fs = new FileStream(log.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                var take = (int)Math.Min(fs.Length, 16384);
                fs.Seek(-take, SeekOrigin.End);
                var buf = new byte[take];
                var read = fs.Read(buf, 0, take);
                tail = System.Text.Encoding.UTF8.GetString(buf, 0, read);
            }
            var kind = ReplayJournalScan.ExitKind(tail);
            if (kind == "killed" && CrashReportSince(ended.AddMinutes(-2))) kind = "crash";
            return kind;
        }
        catch { return "unknown"; }
    }

    private static bool CrashReportSince(DateTime since)
    {
        try
        {
            var sentry = Path.Combine(Godot.OS.GetUserDataDir(), "sentry", "reports");
            if (Directory.Exists(sentry)
                && Directory.EnumerateFiles(sentry, "*", SearchOption.AllDirectories)
                    .Any(f => File.GetLastWriteTimeUtc(f) >= since))
                return true;
        }
        catch { }
        foreach (var root in new[]
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Microsoft", "Windows", "WER"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "Windows", "WER"),
        })
            foreach (var kind in new[] { "ReportArchive", "ReportQueue" })
            {
                try
                {
                    var dir = Path.Combine(root, kind);
                    if (Directory.Exists(dir)
                        && Directory.EnumerateDirectories(dir, "App*_SlayTheSpire2*")
                            .Any(d => Directory.GetLastWriteTimeUtc(d) >= since))
                        return true;
                }
                catch { }
            }
        return false;
    }

    private static bool EndsWithNewline(string file)
    {
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (fs.Length == 0) return true;
            fs.Seek(-1, SeekOrigin.End);
            return fs.ReadByte() == '\n';
        }
        catch { return true; }
    }

    private static bool HasTerminal(string file)
    {
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var take = (int)Math.Min(fs.Length, 4096);
            if (take == 0) return false;
            fs.Seek(-take, SeekOrigin.End);
            var buf = new byte[take];
            var read = fs.Read(buf, 0, take);
            var tail = System.Text.Encoding.UTF8.GetString(buf, 0, read);
            var at = tail.LastIndexOf("\"t\":\"end\"", StringComparison.Ordinal);
            return at >= 0 && tail.IndexOf('\n', at) >= 0;
        }
        catch { return true; }
    }
}
