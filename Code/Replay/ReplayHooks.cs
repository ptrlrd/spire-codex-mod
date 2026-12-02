using System.Runtime.CompilerServices;
using System;
using System.Reflection;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using HarmonyLib;
using SpireCodex.Core;

namespace SpireCodex.Replay;

internal static class ReplayHooks
{
    private static int _decision;

    // v10, co-op: whose the open decision (and the one before it) is; null for a shared one
    // (map, treasure) or outside co-op. See OwnsDecision.
    private static object? _decisionOwner;
    private static object? _prevDecisionOwner;
    private static string? _decisionType;

    private static PropertyInfo? _selectorProp;
    private static PropertyInfo? _runManagerProp;
    private static PropertyInfo? _selectorStackProp;
    private static MethodInfo? _getSelector;

    private static bool _keywordsResolved;

    private const string EnchantSelectType = "deck_select_enchant";
    private const string TransformSelectType = "deck_select_transform";
    private const string UpgradeSelectType = "deck_select_upgrade";

    private static int _pendingReroll;

    public static bool PlayerDied { get; private set; }

    // v10: the game won the run (RunManager.OnEnded(isVictory: true)). A win then kills every
    // player (RunManager.GuaranteeKillAllPlayers), so the hp each player had at the win is kept.
    public static bool RunWon { get; private set; }
    private static readonly Dictionary<object, int> _hpAtWin = new(ReferenceEqualityComparer.Instance);

    public static int? HpAtWin(object? player)
        => player != null && _hpAtWin.TryGetValue(player, out var hp) ? hp : null;


    public static void CloseOpenDecision() => DemoteDecision();

    public static string? ResumeCombatIfInFight()
    {
        try
        {
            var room = Reflect.GetMember(Core.Sts2Access.LiveRunState, "CurrentRoom");
            var combat = Reflect.GetMember(room, "CombatState");
            if (combat == null) return null;
            var encounter = Ids.Bare(Reflect.GetString(Reflect.GetMember(combat, "Encounter"), "Id"));
            if (encounter == null) return null;

            var floorKey = ReplayRecorder.FloorKey;
            _combatFloorKey = floorKey;
            _floorEncounters = new Dictionary<string, int>();
            _combatId = $"{floorKey}:{encounter}";
            _hpLostInCombat = null;
            return _combatId;
        }
        catch { return null; }
    }

    public static void ResetRun()
    {
        PlayerDied = false;
        RunWon = false;
        _hpAtWin.Clear();
        _decisionOwner = null;
        _prevDecisionOwner = null;
        _pendingBuys.Clear();
        _combatId = null;
        _combatFloorKey = null;
        _floorEncounters = null;
        _hpLostInCombat = null;
        _combatWon = false;
        _extraTurnPending = null;
        _selectByInstance = null;
        _selected = null;
        _selectDecision = 0;
        _selectDecisionType = null;
        _selectPlayer = null;
        _eventDecision = 0;
        _eventPageIndex = -1;
        _eventId = null;
        _peerEventChoice.Clear();
        ResetAttacks();
        _pendingDeckKind = null;
        _treasureOfferIds = null;
    }

    private static void PurchaseAttempt(object __instance, bool __1) => StartPurchase(__instance, __1);

    private static void PurchaseAttemptLegacy(object __instance) => StartPurchase(__instance, false);

    private static void StartPurchase(object entry, bool ignoreCost)
    {
        try
        {
            var kind = ShopKind(entry);
            var id = Ids.Bare(Reflect.GetString(Reflect.GetMember(entry, "Model"), "Id"))
                ?? Ids.Bare(Reflect.GetString(
                       Reflect.GetMember(Reflect.GetMember(entry, "CreationResult"), "Card"), "Id"));
            var pending = new PendingBuy(kind, id, null);
            _pendingBuys[entry] = pending;

            if (!ShopRows.PurchaseCanStart(Reflect.GetBool(entry, "IsStocked", true),
                    Reflect.GetBool(entry, "EnoughGold", true), ignoreCost)) return;

            var player = Reflect.GetMember(entry, "Player");
            var line = ReplayRecorder.Line("buy_start");
            if (line == null) return;
            EntryFields(line, entry, player, kind, id, null)
                .Who(player, legacy: true)
                .Set("price", Reflect.GetInt(entry, "Cost", 0))
                .Set("cost_resource", "gold")
                .Set("gold_before", Reflect.GetInt(player, "Gold", 0))
                .SetFlag("ignore_cost", ignoreCost)
                .Emit();
            if (line.Seq > 0) _pendingBuys[entry] = pending with { StartSeq = line.Seq };
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private sealed record PendingBuy(string Kind, string? Id, long? StartSeq);

    private static readonly Dictionary<object, PendingBuy> _pendingBuys = new(ReferenceEqualityComparer.Instance);

    private static string ShopKind(object entry)
    {
        var chain = new List<string>();
        for (var t = entry.GetType(); t != null; t = t.BaseType) chain.Add(t.Name);
        return ShopRows.Kind(chain);
    }

    private static ReplayLine EntryFields(ReplayLine line, object entry, object? player, string kind, string? id,
                                          long? purchaseId)
    {
        var (model, amount) = kind == "blitz" ? Core.RoomExport.BlitzDetail(entry) : (null, null);
        return ShopRows.Entry(line, purchaseId, kind,
            player == null ? null : ShopSlot(player, entry, kind), id,
            Reflect.GetMember(entry, "Id") as uint?, entry.GetType().Name,
            Reflect.GetString(entry, "MerchantEntryType"), model, amount);
    }

    private static Dictionary<string, int>? _offerIndex;

    private static int _prevDecision;
    private static Dictionary<string, int>? _prevOfferIndex;

    private static HashSet<string>? _ambiguousOffers;

    private static void DemoteDecision()
    {
        FlushSelectOutcome();
        if (_decision > 0)
        {
            _prevDecision = _decision;
            _prevDecisionOwner = _decisionOwner;
            _prevOfferIndex = _offerIndex;
        }
        _decision = 0;
        _decisionType = null;
        _decisionOwner = null;
        _offerIndex = null;
        _ambiguousOffers = null;
    }

    private static void FlushSelectOutcome()
    {
        var picked = _selected;
        var owner = _selectDecision;
        var ownerType = _selectDecisionType;
        var ownerPlayer = _selectPlayer;
        _selected = null;
        _selectByInstance = null;
        _selectDecision = 0;
        _selectDecisionType = null;
        _selectPlayer = null;
        if (picked == null || owner <= 0) return;
        ReplayRecorder.Line("outcome")
            ?.Set("decision_id", owner)
            .Set("decision_type", ownerType)
            .Set("outcome", picked.Count > 0 ? "select" : "decline")
            .Set("selected_option_indices", picked)
            .Who(ownerPlayer)
            .Set("n_selected", picked.Count)
            .Emit();
    }

    private static int? SelectIndexOf(object? card)
    {
        if (_selectByInstance == null || card == null) return null;
        var instance = CardInstances.Of(card);
        if (instance == 0 || !_selectByInstance.TryGetValue(instance, out var idx)) return null;
        var picks = _selected ??= new List<int>();
        if (!picks.Contains(idx)) picks.Add(idx);
        return idx;
    }

    public static void Apply(Harmony harmony)
    {
        var hook = HookPatcher.FindType("MegaCrit.Sts2.Core.Hooks.Hook");
        if (hook == null)
        {
            MainFile.Logger.Info("replay-hooks: Hook type not found; replay disabled");
            return;
        }

        var me = typeof(ReplayHooks);
        var n = 0;
        var attempted = 0;

        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterMapGenerated", me, nameof(MapGenerated));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterRoomEntered", me, nameof(RoomEntered));

        var runManager = HookPatcher.FindType("MegaCrit.Sts2.Core.Runs.RunManager");
        attempted++; n += HookPatcher.PatchOn(harmony, runManager, "SetActInternal", me, nameof(ActStarting), 1);
        attempted++; n += HookPatcher.PatchOn(harmony, runManager, "EnterMapCoord", me, nameof(MapCoordChosen), 1);
        attempted++; n += HookPatcher.PatchOn(harmony, runManager, "ExitCurrentRoom", me, nameof(RoomExiting), 0);
        attempted++; n += HookPatcher.PatchOn(harmony, runManager, "ResumePreviousRoom", me, nameof(RoomResuming), 0);
        attempted++; n += HookPatcher.PatchOn(harmony, runManager, "OnEnded", me, nameof(RunEnding), 1);

        // v10 action stream: the game's own replay writer hears every queued action, resume,
        // player choice and checksum (it keeps only those inside combat); these prefixes run
        // before that filter, so the journal gets the whole run.
        var replayWriter = HookPatcher.FindType("MegaCrit.Sts2.Core.Multiplayer.Replay.CombatReplayWriter");
        attempted++; n += HookPatcher.PatchOn(harmony, replayWriter, "RecordGameAction", me, nameof(StreamGameAction), 1);
        attempted++; n += HookPatcher.PatchOn(harmony, replayWriter, "RecordActionResume", me, nameof(StreamActionResume), 1);
        attempted++; n += HookPatcher.PatchOn(harmony, replayWriter, "RecordPlayerChoice", me, nameof(StreamPlayerChoice), 3);
        attempted++; n += HookPatcher.PatchOn(harmony, replayWriter, "RecordChecksum", me, nameof(StreamChecksum), 3);
        attempted++; n += HookPatcher.PatchOn(harmony, replayWriter, "RecordInitialState", me, nameof(StreamIds), 1);
        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Rooms.MapRoom"),
            "EnterInternal", me, nameof(MapRoomEntered), 2);
        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.MapCmd"),
            "SetBossEncounter", me, nameof(BossSwapped), 2);
        var mapPoint = HookPatcher.FindType("MegaCrit.Sts2.Core.Map.MapPoint");
        attempted++; n += HookPatcher.PatchOn(harmony, mapPoint, "AddQuest", me, nameof(QuestAdded), 1, postfix: true);
        attempted++; n += HookPatcher.PatchOn(harmony, mapPoint, "RemoveQuest", me, nameof(QuestRemoved), 1, postfix: true);

        attempted++; n += HookPatcher.Patch(harmony, hook, "BeforeCombatStart", me, nameof(CombatStart));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterCombatEnd", me, nameof(CombatEnd));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterPlayerTurnStart", me, nameof(PlayerTurnStart));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterSideTurnStart", me, nameof(SideTurnStart));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterTurnEnd|BeforeTurnEnd|AfterSideTurnEnd", me, nameof(TurnEnd));
        attempted++; n += HookPatcher.Patch(harmony, hook, "BeforeCardPlayed", me, nameof(CardPlayed));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterCardDrawn", me, nameof(CardDrawn));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterCardDiscarded", me, nameof(CardDiscarded));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterCardExhausted", me, nameof(CardExhausted));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterShuffle", me, nameof(Shuffled));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterDamageGiven", me, nameof(DamageGiven));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterDamageReceived", me, nameof(DamageReceived));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterPowerAmountChanged", me, nameof(PowerChanged));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterBlockGained", me, nameof(BlockGained));

        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterFlush", me, nameof(HandFlushed));
        attempted++; n += HookPatcher.Patch(harmony, hook, "BeforeCombatStart", me, nameof(OpeningDrawOrder));
        var cardCmd = HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.CardCmd");
        attempted++; n += HookPatcher.PatchOn(harmony, cardCmd, "Afflict", me, nameof(CardAfflicted), 3,
                                 firstParamType: "AfflictionModel", postfix: true);
        attempted++; n += HookPatcher.PatchOn(harmony, cardCmd, "ClearAffliction", me, nameof(AfflictionCleared), 1,
                                 firstParamType: "CardModel");
        attempted++; n += HookPatcher.Patch(harmony, hook, "ShouldPlay", me, nameof(PlayRefused), postfix: true);
        attempted++; n += HookPatcher.PatchOn(harmony, HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.CardCmd"),
                                 "MoveToResultPileWithoutPlaying", me, nameof(AutoPlayDeclined), 2);
        _autoPlayType = HookPatcher.FindType("MegaCrit.Sts2.Core.Entities.Cards.AutoPlayType");

        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Entities.Creatures.Creature"),
            "ClearBlock", me, nameof(BlockClearing), 0);
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterBlockCleared", me, nameof(BlockCleared));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterPreventingBlockClear", me, nameof(BlockClearPrevented));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterBlockBroken", me, nameof(BlockBroken));
        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Entities.Creatures.Creature"),
            "LoseBlockInternal", me, nameof(BlockLost), 1);
        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine.MonsterMoveStateMachine"),
            "RollMove", me, nameof(MoveRolled), 3, postfix: true);
        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.MonsterMoves.MonsterMoveStateMachine.MoveState"),
            "PerformMove", me, nameof(MovePerformed), 1);
        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.CreatureCmd"),
            "Heal", me, nameof(Healed), 3);
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterCurrentHpChanged", me, nameof(HpChanged));

        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.CreatureCmd"),
            "SetMaxHp", me, nameof(MaxHpSet), 2);
        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.CreatureCmd"),
            "SetCurrentHp", me, nameof(CurrentHpSet), 2);
        _combatManagerType = HookPatcher.FindType("MegaCrit.Sts2.Core.Combat.CombatManager");
        if (_combatManagerType == null)
            MainFile.Logger.Info("replay-hooks: CombatManager not found; a monster heal during "
                                 + "combat end may emit a spare hp row, and power_lost rows lose post_combat");

        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterGoldGained", me, nameof(GoldGained));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterOrbChanneled", me, nameof(OrbChanneled));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterOrbEvoked", me, nameof(OrbEvoked));
        var playerCmd = HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.PlayerCmd");
        attempted++; n += HookPatcher.PatchOn(harmony, playerCmd, "LoseGold", me, nameof(GoldLosing), 3);
        attempted++; n += HookPatcher.PatchOn(harmony, playerCmd, "LoseGold", me, nameof(GoldLost), 3, postfix: true);
        _merchantEntryType = HookPatcher.FindType("MegaCrit.Sts2.Core.Entities.Merchant.MerchantEntry");
        var pcs = HookPatcher.FindType("MegaCrit.Sts2.Core.Entities.Players.PlayerCombatState");
        var cardModel = HookPatcher.FindType("MegaCrit.Sts2.Core.Models.CardModel");
        _cardModelType = cardModel;
        attempted++; n += HookPatcher.PatchOn(harmony, pcs, "set_Energy", me, nameof(EnergySet), 1);
        attempted++; n += HookPatcher.PatchOn(harmony, pcs, "ResetEnergy", me, nameof(EnergyResetting), 0);
        attempted++; n += HookPatcher.PatchOn(harmony, pcs, "AddMaxEnergyToCurrent", me, nameof(EnergyCarrying), 0);
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterEnergyReset", me, nameof(EnergyReset));
        attempted++; n += HookPatcher.PatchOn(harmony, cardModel, "SpendResources", me, nameof(CardSpending), 0);
        attempted++; n += HookPatcher.PatchOn(harmony, cardModel, "SpendEnergy", me, nameof(CardEnergyPaying), 1);
        attempted++; n += HookPatcher.PatchOn(harmony, cardModel, "SpendEnergy", me, nameof(CardEnergyPaid), 1, postfix: true);
        _costModifiers = HookPatcher.FindType("MegaCrit.Sts2.Core.Entities.Cards.CostModifiers");
        attempted++; n += HookPatcher.PatchOn(harmony, pcs, "RecalculateCardValues", me, nameof(HandCostsSampled), 0, postfix: true);
        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Combat.History.CombatHistory"),
            "StarsModified", me, nameof(StarsModified), 3);
        attempted++; n += HookPatcher.PatchOn(harmony, cardModel, "SpendStars", me, nameof(CardStarsPaying), 1);
        attempted++; n += HookPatcher.PatchOn(harmony, cardModel, "SpendStars", me, nameof(CardStarsPaid), 1, postfix: true);
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterForge", me, nameof(Forged));
        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.OrbCmd"), "Evoke", me, nameof(OrbEvoking), 4);
        var orbModel = HookPatcher.FindType("MegaCrit.Sts2.Core.Models.OrbModel");
        foreach (var orbType in OrbTypesWithPassive(orbModel))
        {
            attempted++; n += HookPatcher.PatchOn(harmony, orbType, "Passive", me, nameof(OrbPassive), 2);
        }

        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Models.PowerModel"),
            "RemoveInternal", me, nameof(PowerRemoved), 0);
        attempted++; n += HookPatcher.Patch(harmony, hook, "BeforePowerAmountChanged", me, nameof(PowerChanging));
        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Models.PowerModel"),
            "ApplyInternal", me, nameof(PowerApplied), 3);
        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Combat.History.CombatHistory"),
            "PowerReceived", me, nameof(PowerReceived), 4);

        attempted++; n += HookPatcher.PatchOn(harmony, HookPatcher.FindType("MegaCrit.Sts2.Core.Rewards.CardReward"),
                                 "Populate", me, nameof(CardRewardPopulated), 0, postfix: true);
        attempted++; n += HookPatcher.PatchOn(harmony, HookPatcher.FindType("MegaCrit.Sts2.Core.Rewards.CardReward"),
                                 "OnSkipped", me, nameof(CardRewardSkipped), 0);
        attempted++; n += HookPatcher.PatchOn(harmony, HookPatcher.FindType("MegaCrit.Sts2.Core.Rewards.CardReward"),
                                 "Reroll", me, nameof(CardRewardRerolled), 0);

        attempted++; n += HookPatcher.PatchOn(harmony, HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.CardSelectCmd"),
                                 "FromDeckGeneric", me, nameof(DeckSelectOffered), 4);

        attempted++; n += HookPatcher.PatchOn(harmony, HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.CardSelectCmd"),
                                 "LogChoice", me, nameof(SelectionReturned), 2);

        attempted++; n += HookPatcher.PatchOn(harmony, HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.CardSelectCmd"),
                                 "FromDeckForEnchantment", me, nameof(EnchantSelectOffered), 4,
                                 firstParamType: "IReadOnlyList`1");

        attempted++; n += HookPatcher.Patch(harmony, hook, "BeforeCardRemoved", me, nameof(CardRemoved));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterItemPurchased", me, nameof(ItemPurchased));
        var merchantEntry = HookPatcher.FindType("MegaCrit.Sts2.Core.Entities.Merchant.MerchantEntry");
        var purchaseHooked = HookPatcher.PatchOn(harmony, merchantEntry,
            "OnTryPurchaseUnsynchronized", me, nameof(PurchaseAttempt), 2);
        if (purchaseHooked == 0)
            purchaseHooked = HookPatcher.PatchOn(harmony, merchantEntry,
                "OnTryPurchaseWrapper", me, nameof(PurchaseAttemptLegacy), 2);
        attempted++; n += purchaseHooked;
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterCardGeneratedForCombat", me, nameof(CardGenerated));
        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Combat.CombatState"),
            "CloneCard", me, nameof(CardCloned), 1, postfix: true);
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterRewardTaken", me, nameof(RewardTaken));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterCardChangedPiles", me, nameof(CardChangedPiles));

        attempted++; n += HookPatcher.PatchOn(harmony, HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.CardCmd"),
                                 "Upgrade", me, nameof(UpgradesStarting), 2, firstParamType: "IEnumerable`1");
        attempted++; n += HookPatcher.PatchOn(harmony, HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.CardCmd"),
                                 "Upgrade", me, nameof(UpgradesDone), 2, firstParamType: "IEnumerable`1", postfix: true);
        attempted++; n += HookPatcher.PatchOn(harmony, HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.CardCmd"),
                                 "Downgrade", me, nameof(DowngradeStarting), 1);
        attempted++; n += HookPatcher.PatchOn(harmony, HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.CardCmd"),
                                 "Downgrade", me, nameof(CardDowngraded), 1, postfix: true);

        // v0.113 renamed the pair to original.AfterThisWasTransformedInto(replacement) then
        // replacement.AfterThisWasTransformedFrom(original) (CardCmd.cs:359-360); the old
        // zero-argument names stopped matching and v0.113 journals carry no transform row.
        // The non-virtual Into carries both cards in one call, so patch it when it exists.
        attempted++;
        var transformedInto = HookPatcher.PatchOn(harmony, cardModel,
            "AfterThisWasTransformedInto", me, nameof(TransformedInto), 1);
        n += transformedInto;
        if (transformedInto == 0)
        {
            attempted++; n += HookPatcher.PatchOn(harmony, cardModel,
                                     "AfterTransformedFrom", me, nameof(TransformedFrom), 0);
            attempted++; n += HookPatcher.PatchOn(harmony, cardModel,
                                     "AfterTransformedTo", me, nameof(TransformedTo), 0);
        }

        attempted++; n += HookPatcher.PatchOn(harmony, HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.CardCmd"),
                                 "Enchant", me, nameof(CardEnchanted), 3,
                                 firstParamType: "EnchantmentModel", postfix: true);

        attempted++; n += HookPatcher.PatchOn(harmony, HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.RelicCmd"),
                                 "Obtain", me, nameof(RelicObtained), 3);
        attempted++; n += HookPatcher.PatchOn(harmony, HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.RelicCmd"),
                                 "Remove", me, nameof(RelicRemoved), 1, postfix: true);
        attempted++; n += HookPatcher.PatchOn(harmony, HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.RelicCmd"),
                                 "Replace", me, nameof(RelicReplacing), 2);
        attempted++; n += HookPatcher.Patch(harmony, hook, "BeforePotionUsed", me, nameof(PotionStarting));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterPotionUsed", me, nameof(PotionUsed));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterPotionProcured", me, nameof(PotionProcured));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterPotionDiscarded", me, nameof(PotionDiscarded));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterRestSiteHeal", me, nameof(RestHeal));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterRestSiteSmith", me, nameof(RestSmith));

        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterRoomEntered", me, nameof(RestSiteEntered));
        var restSync = HookPatcher.FindType("MegaCrit.Sts2.Core.Multiplayer.Game.RestSiteSynchronizer");
        var restPatched = 0;
        attempted++; restPatched += HookPatcher.PatchOn(harmony, restSync, "ChooseOption", me,
                                        nameof(RestChoosing), 2, firstParamType: "Player");
        attempted++; restPatched += HookPatcher.PatchOn(harmony, restSync, "ChooseOption", me,
                                        nameof(RestChosen), 2, firstParamType: "Player", postfix: true);
        n += restPatched;
        _restFunnel = restPatched == 2;
        var playerType = HookPatcher.FindType("MegaCrit.Sts2.Core.Entities.Players.Player");
        _restOptionsFor = playerType == null ? null
            : restSync?.GetMethod("GetOptionsForPlayer", new[] { playerType });
        if (_restOptionsFor == null)
            MainFile.Logger.Info("replay-hooks: GetOptionsForPlayer(Player) not found; rest rows omit option");
        attempted++; n += HookPatcher.PatchOn(harmony, HookPatcher.FindType("MegaCrit.Sts2.Core.Models.RelicModel"),
                                 "InvokeDisplayAmountChanged", me, nameof(RelicCounterChanged), 0, postfix: true);

        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Models.EventModel"),
            "SetEventState", me, nameof(EventPageShown), 2, postfix: true);
        var eventModel = HookPatcher.FindType("MegaCrit.Sts2.Core.Models.EventModel");
        var beginEventArgs = eventModel?.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Any(m => m.Name == "BeginEvent" && m.GetParameters().Length == 3) == true ? 3 : 2;
        attempted++; n += HookPatcher.PatchOn(harmony, eventModel,
            "BeginEvent", me, nameof(EventBegun), beginEventArgs);
        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Multiplayer.Game.EventSynchronizer"),
            "ChooseOptionForEvent", me, nameof(EventOptionChosen), 2, firstParamType: "Player");
        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Nodes.Rooms.NEventRoom"),
            "OptionButtonClicked", me, nameof(EventProceedClicked), 2, firstParamType: "EventOption");
        var sphere = HookPatcher.FindType("MegaCrit.Sts2.Core.Events.Custom.CrystalSphereEvent.CrystalSphereMinigame");
        attempted++; n += HookPatcher.PatchOn(harmony, sphere, "CellClicked", me, nameof(SphereDug), 1);
        attempted++; n += HookPatcher.PatchOn(harmony, sphere, "OnItemRevealed", me, nameof(SphereRevealed), 1);
        attempted++; n += HookPatcher.PatchOn(harmony, sphere, "ForceMinigameEnd", me, nameof(SphereEnding), 0);

        var eventOption = HookPatcher.FindType("MegaCrit.Sts2.Core.Events.EventOption");
        _optLockedProp = eventOption?.GetProperty("IsLocked",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        _optProceedProp = eventOption?.GetProperty("IsProceed",
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
        if (_optLockedProp == null || _optProceedProp == null)
            MainFile.Logger.Info("replay-hooks: EventOption.IsLocked/IsProceed not found; "
                                 + "event option selectability and proceed rows are omitted");
        _addVarsMethod = HookPatcher
            .FindType("MegaCrit.Sts2.Core.Localization.DynamicVars.DynamicVarSet")
            ?.GetMethod("AddTo", BindingFlags.Public | BindingFlags.Instance);
        if (_addVarsMethod == null)
            MainFile.Logger.Info("replay-hooks: DynamicVarSet.AddTo not found; "
                                 + "event option label/desc are omitted");

        attempted++; n += HookPatcher.Patch(harmony, hook, "BeforeAttack", me, nameof(AttackOpened));
        attempted++; n += HookPatcher.Patch(harmony, hook, "ModifyAttackHitCount", me, nameof(AttackHitCount), postfix: true);
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterAttack", me, nameof(AttackClosed));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterModifyingDamageAmount", me, nameof(DamageModified));
        attempted++; n += HookPatcher.Patch(harmony, hook, "BeforeDamageReceived", me, nameof(DamageLanding));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterModifyingHpLostBeforeOsty", me, nameof(HpLossModified));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterModifyingHpLostAfterOsty", me, nameof(HpLossModified));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterModifyingBlockAmount", me, nameof(BlockModified));
        attempted++; n += HookPatcher.PatchOn(harmony, HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.CardSelectCmd"),
                                 "FromDeckForUpgrade", me, nameof(UpgradeSelectOffered), 2);
        attempted++; n += HookPatcher.PatchOn(harmony, HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.CardSelectCmd"),
                                 "FromDeckForTransformation", me, nameof(TransformSelectOffered), 3);
        attempted++; n += HookPatcher.PatchOn(harmony, HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.CardSelectCmd"),
                                 "FromDeckForRemoval", me, nameof(RemovalSelectEntering), 3);
        attempted++; n += HookPatcher.PatchOn(harmony, HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.CardSelectCmd"),
                                 "FromDeckForRemoval", me, nameof(RemovalSelectLeft), 3, postfix: true);
        var treasureSync = HookPatcher.FindType("MegaCrit.Sts2.Core.Multiplayer.Game.TreasureRoomRelicSynchronizer");
        attempted++; n += HookPatcher.PatchOn(harmony, treasureSync, "BeginRelicPicking", me, nameof(TreasureOffered), 0, postfix: true);
        // v0.114 added a roundIndex: OnPicked(Player, int?, int).
        attempted++;
        var picked = treasureSync?.GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Any(m => m.Name == "OnPicked" && m.GetParameters().Length == 3) == true ? 3 : 2;
        n += HookPatcher.PatchOn(harmony, treasureSync, "OnPicked", me, nameof(TreasurePicked), picked);
        attempted++; n += HookPatcher.PatchOn(harmony, treasureSync, "CompleteWithNoRelics", me, nameof(TreasureEmpty), 0);
        var relicReward = HookPatcher.FindType("MegaCrit.Sts2.Core.Rewards.RelicReward");
        attempted++; n += HookPatcher.PatchOn(harmony, relicReward, "OnSelect", me, nameof(RelicRewardSelecting), 0);
        attempted++; n += HookPatcher.PatchOn(harmony, relicReward, "OnSkipped", me, nameof(RelicRewardSkipped), 0);

        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterTakingExtraTurn", me, nameof(ExtraTurnTaken));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterDeath", me, nameof(CreatureDied));
        var creatureCmd = HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.CreatureCmd");
        attempted++; n += HookPatcher.PatchOn(harmony, creatureCmd, "Kill", me, nameof(KillStarting), 2,
                                 firstParamType: "IReadOnlyCollection`1");
        attempted++;
        try
        {
            // The funnel every Damage overload ends in. v0.114 added a trailing
            // ModifyDamageHookType and moved the work to an IEnumerable<DamageTargetData>
            // overload (the IEnumerable<Creature> one now forwards to it); before that it was
            // the 7-parameter IEnumerable<Creature> one. Patch only the innermost, so a hit is
            // seen once.
            var damageFunnels = creatureCmd?.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => m.Name == "Damage" && m.GetParameters() is { Length: 7 or 8 } ps
                            && ps[1].ParameterType.Name == "IEnumerable`1"
                            && ps[2].ParameterType == typeof(decimal))
                .ToList();
            var damageFunnel = damageFunnels?.FirstOrDefault(m =>
                                   m.GetParameters()[1].ParameterType.GetGenericArguments()
                                       .FirstOrDefault()?.Name == "DamageTargetData")
                               ?? damageFunnels?.FirstOrDefault();
            if (damageFunnel != null)
            {
                harmony.Patch(damageFunnel, prefix: new HarmonyMethod(typeof(ReplayHooks).GetMethod(
                    nameof(DamageStarting), BindingFlags.NonPublic | BindingFlags.Static)));
                n++;
            }
            else MainFile.Logger.Info("hooks: CreatureCmd.Damage(targets, amount, ...) not found");
        }
        catch (Exception e) { MainFile.Logger.Info($"hooks: patching Damage failed: {e.Message}"); }
        BindCombatEndEvents();

        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Combat.CombatManager"),
            "AfterCreatureAdded", me, nameof(CreatureAdded), 1);
        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Combat.CombatState"),
            "CreatureEscaped", me, nameof(CreatureEscaped), 1);
        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Models.Powers.DoomPower"),
            "DoomKill", me, nameof(DoomKillStarting), 1);
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterDiedToDoom", me, nameof(DoomKillDone));
        attempted++; n += HookPatcher.Patch(harmony, hook, "BeforeSideTurnStart", me, nameof(IntentTurnStarting));
        attempted++; n += HookPatcher.Patch(harmony, hook, "AfterPlayerTurnStart", me, nameof(IntentsShown));
        attempted++; n += HookPatcher.Patch(harmony, hook, "BeforeTurnEnd|BeforeSideTurnEnd", me, nameof(IntentsCommitted));
        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Models.MonsterModel"),
            "SetMoveImmediate", me, nameof(MoveSetImmediate), 2);
        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.DevConsole.DevConsole"),
            "ProcessCommand", me, nameof(ConsoleCommand), 3, firstParamType: "Player");

        _selectorProp = Reflect.StaticProperty(
            HookPatcher.FindType("MegaCrit.Sts2.Core.Commands.CardSelectCmd"), "Selector");
        if (_selectorProp == null)
        {
            // v0.114: one selector stack per player, RunManager.Instance.CardSelectorStack
            // .GetSelector(player), null when a human chooses (same meaning as Selector was).
            var runManagerType = HookPatcher.FindType("MegaCrit.Sts2.Core.Runs.RunManager");
            _selectorStackProp = runManagerType?.GetProperty("CardSelectorStack",
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            _runManagerProp = Reflect.StaticProperty(runManagerType, "Instance");
            _getSelector = HookPatcher.FindType("MegaCrit.Sts2.Core.CardSelection.CardSelectorStack")
                ?.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == "GetSelector" && m.GetParameters().Length == 1);
            if (_selectorStackProp == null || _runManagerProp == null || _getSelector == null)
                MainFile.Logger.Info("replay-hooks: CardSelectCmd.Selector and CardSelectorStack.GetSelector "
                                     + "not found; pick rows will omit `selector`");
        }
        _keywordsResolved = HookPatcher.FindType("MegaCrit.Sts2.Core.Models.CardModel")
            ?.GetProperty("Keywords", BindingFlags.Instance | BindingFlags.Public) != null;
        if (!_keywordsResolved)
            MainFile.Logger.Info("replay-hooks: CardModel.Keywords not found; "
                                 + "play rows will omit `keywords`");

        // Every teammate decision that targets a run location (rewards, shop buys, event and
        // rest options, shared-event votes, gold loss, card removal, chests, Crystal Sphere
        // rewards) is handed to its handlers here, with the sender's net id, when this client
        // applies it. See PeerMessageArrived.
        attempted++; n += HookPatcher.PatchOn(harmony,
            HookPatcher.FindType("MegaCrit.Sts2.Core.Multiplayer.Game.RunLocationTargetedMessageBuffer"),
            "CallHandlersOfType", me, nameof(PeerMessageArrived), 3, firstParamType: "Type");

        ArrowHooks.Apply(harmony, hook, ref n, ref attempted);
        BindLiveCards(runManager);

        MainFile.Logger.Info($"replay-hooks: {n}/{attempted} patched");
    }

    private static ReplayLine MapNode(object node)
    {
        var line = new ReplayLine("n")
            .Set("coord", Coord(Reflect.GetMember(node, "coord")))
            .Set("kind", Reflect.GetMember(node, "PointType")?.ToString()?.ToLowerInvariant())
            .Set("children", Enumerate(Reflect.GetMember(node, "Children"))
                .Select(c => Coord(Reflect.GetMember(c, "coord")) ?? "")
                .ToList());
        var quests = QuestIds(node);
        if (quests.Count > 0) line.Set("quests", quests);
        return line;
    }

    private static void MapGenerated(object __0, object __1, int __2)
    {
        try
        {
            FlushPendingAct(__0, __2);
            var line = ReplayRecorder.Line("map");
            if (line == null) return;
            var nodes = new List<ReplayLine>();
            foreach (var node in Enumerate(Reflect.Call(__1, "GetAllMapPoints")))
                nodes.Add(MapNode(node));

            foreach (var extra in new[] { "StartingMapPoint", "BossMapPoint", "SecondBossMapPoint" })
                if (Reflect.GetMember(__1, extra) is { } point)
                {
                    var coord = Coord(Reflect.GetMember(point, "coord"));
                    if (coord == null || nodes.Any(n => (n.Fields.TryGetValue("coord", out var c)
                                                        ? c as string : null) == coord)) continue;
                    nodes.Add(MapNode(point));
                }
            var actModel = ElementAt(Reflect.GetMember(__0, "Acts"), __2);
            line.Set("act", __2 + 1)
                .Set("gen", MapGeneration())
                .Set("boss", Ids.Bare(Reflect.GetString(
                    Reflect.GetMember(actModel, "BossEncounter"), "Id")))
                .Set("boss2", Ids.Bare(Reflect.GetString(
                    Reflect.GetMember(actModel, "SecondBossEncounter"), "Id")))
                .Set("ancient", Ids.Bare(Reflect.GetString(
                    Reflect.GetMember(actModel, "Ancient"), "Id")))
                .Set("ancient_coord", Coord(Reflect.GetMember(
                    Reflect.GetMember(__1, "StartingMapPoint"), "coord")))
                .Set("boss_coord", Coord(Reflect.GetMember(
                    Reflect.GetMember(__1, "BossMapPoint"), "coord")))
                .Set("boss2_coord", Coord(Reflect.GetMember(
                    Reflect.GetMember(__1, "SecondBossMapPoint"), "coord")))
                .Set("nodes", nodes)
                .Emit();
            var points = new HashSet<object>(ReferenceEqualityComparer.Instance);
            foreach (var node in Enumerate(Reflect.Call(__1, "GetAllMapPoints"))) points.Add(node);
            foreach (var extra in new[] { "StartingMapPoint", "BossMapPoint", "SecondBossMapPoint" })
                if (Reflect.GetMember(__1, extra) is { } point) points.Add(point);
            _mapPoints = points;
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static int? MapGeneration()
    {
        try
        {
            var mgr = Reflect.GetStatic(
                HookPatcher.FindType("MegaCrit.Sts2.Core.Runs.RunManager"), "Instance");
            return Reflect.GetMember(
                Reflect.GetMember(mgr, "MapSelectionSynchronizer"), "MapGenerationCount") as int?;
        }
        catch { return null; }
    }

    private static void RoomEntered(object __0, object __1)
    {
        try
        {
            DemoteDecision();
            _pendingBuys.Clear();

            var kind = __1.GetType().Name.Replace("Room", "").ToLowerInvariant();
            var roomType = Reflect.GetMember(__1, "RoomType")?.ToString()?.ToLowerInvariant();
            var floor = Reflect.GetInt(__0, "TotalFloor", -1);
            ReplayRecorder.NoteFloor(floor, Reflect.GetInt(__0, "CurrentActIndex", 0) + 1);
            _resumeFrom = null;
            var depth = Reflect.GetMember(__0, "CurrentRoomCount") is int d ? d : (int?)null;
            ReplayRecorder.Line("room")
                ?.Set("kind", kind)
                .Set("room_type", roomType)
                .Set("depth", depth)
                .Set("point_type", depth == 1 ? PointTypeOf(__0, __1) : null)
                .Set("floor", floor >= 0 ? floor : (int?)null)
                .Set("coord", Coord(Reflect.GetMember(__0, "CurrentMapCoord")))
                .Set("id", Ids.Bare(Reflect.GetString(Reflect.GetMember(__1, "CanonicalEvent"), "Id"))
                           ?? Ids.Bare(Reflect.GetString(__1, "ModelId")))
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static HashSet<object>? _mapPoints;

    private static object? _resumeFrom;

    private static (object State, int Index, string? Name)? _pendingAct;

    private static string RoomKind(object room)
        => room.GetType().Name.Replace("Room", "").ToLowerInvariant();

    private static List<string> QuestIds(object point)
        => Enumerate(Reflect.GetMember(point, "Quests"))
            .Select(q => Ids.Bare(Reflect.GetString(q, "Id")))
            .Where(id => id != null).Select(id => id!).ToList();

    private static void ActStarting(object __instance, int __0)
    {
        try
        {
            var state = Reflect.GetMember(__instance, "State");
            if (state == null) return;
            var name = Ids.Bare(Reflect.GetString(ElementAt(Reflect.GetMember(state, "Acts"), __0), "Id"));
            ReplayRecorder.NoteFloor(-1, __0 + 1);
            _pendingAct = null;
            if (ReplayRecorder.Line("act") is { } line)
                line.Set("act", __0 + 1).Set("name", name).Emit();
            else
                _pendingAct = (state, __0, name);
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void FlushPendingAct(object runState, int actIndex)
    {
        var pending = _pendingAct;
        _pendingAct = null;
        if (pending is not { } p || !ReferenceEquals(p.State, runState) || p.Index != actIndex) return;
        ReplayRecorder.Line("act")?.Set("act", actIndex + 1).Set("name", p.Name).Emit();
    }

    private static string? PointTypeOf(object runState, object room)
    {
        var entry = Reflect.GetMember(runState, "CurrentMapPointHistoryEntry");
        var first = Enumerate(Reflect.GetMember(entry, "Rooms")).FirstOrDefault();
        if (first == null) return null;
        var roomType = Reflect.GetString(room, "RoomType");
        if (roomType == null || Reflect.GetString(first, "RoomType") != roomType) return null;
        if (Reflect.GetString(first, "ModelId") != Reflect.GetString(room, "ModelId")) return null;
        return Reflect.GetString(entry, "MapPointType")?.ToLowerInvariant();
    }

    private static void MapCoordChosen(object __instance, object __0)
    {
        try
        {
            var state = Reflect.GetMember(__instance, "State");
            var map = Reflect.GetMember(state, "Map");
            var pick = Coord(__0);
            if (map == null || pick == null) return;
            var visited = Enumerate(Reflect.GetMember(state, "VisitedMapCoords")).Select(Coord).ToList();
            if (visited.Count == 0 || visited.Contains(pick)) return;

            var from = Reflect.GetMember(state, "CurrentMapPoint");
            if (from == null || ReferenceEquals(from, Reflect.GetMember(map, "BossMapPoint"))) return;
            if (Reflect.GetMember(Reflect.GetMember(from, "coord"), "row") is not int fromRow
                || Reflect.Call(map, "GetRowCount") is not int rows
                || fromRow == rows - 1) return;

            var mapTravel = HookPatcher.FindType("MegaCrit.Sts2.Core.Map.MapTravel");
            var offer = mapTravel?.GetMethod("GetTravelablePointsFrom", BindingFlags.Public | BindingFlags.Static)
                ?.Invoke(null, new[] { state, from });
            var coords = Enumerate(offer)
                .Select(p => Reflect.GetMember(p, "coord"))
                .OrderBy(c => Reflect.GetMember(c, "col") is int col ? col : int.MaxValue)
                .Select(Coord).Where(c => c != null).Select(c => c!).ToList();
            if (coords.Count < 2) return;

            if (ReplayRecorder.Line("decision") is not { } line) return;
            var id = ReplayRecorder.NextDecisionId();
            var options = coords.Select((c, i) => new ReplayLine("o")
                .Set("option_index", i)
                .Set("option_kind", "map_node")
                .Set("option_id", c)
                .SetFlag("presented", true)
                .SetFlag("selectable", true)).ToList();
            line.Set("decision_id", id)
                .Set("decision_type", "map_node")
                .Set("source", "map")
                .Set("from", Coord(Reflect.GetMember(from, "coord")))
                .Set("n_presented", coords.Count)
                .Set("n_selectable", coords.Count);
            if (HookPatcher.FindType("MegaCrit.Sts2.Core.Hooks.Hook")
                    ?.GetMethod("ShouldAllowFreeTravel", BindingFlags.Public | BindingFlags.Static)
                    ?.Invoke(null, new[] { state }) is bool free)
                line.SetFlag("free_travel", free);
            line.Set("options", options).Emit();

            var index = coords.IndexOf(pick);
            ReplayRecorder.Line("outcome")
                ?.Set("decision_id", id)
                .Set("decision_type", "map_node")
                .Set("outcome", "chosen")
                .Set("option_index", index >= 0 ? index : (int?)null)
                .Set("option_id", pick)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void RoomResuming(object __instance)
    {
        try { _resumeFrom = Reflect.GetMember(Reflect.GetMember(__instance, "State"), "CurrentRoom"); }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void RoomExiting(object __instance)
    {
        try
        {
            _peerEventChoice.Clear();
            var state = Reflect.GetMember(__instance, "State");
            var room = Reflect.GetMember(state, "CurrentRoom");
            var resuming = room != null && ReferenceEquals(room, _resumeFrom);
            _resumeFrom = null;
            if (room == null) return;
            var depth = Reflect.GetMember(state, "CurrentRoomCount") is int d ? d : (int?)null;
            ReplayRecorder.Line("room_exit")
                ?.Set("kind", RoomKind(room))
                .Set("depth", depth)
                .Emit();
            if (!resuming || depth is not int dd || dd < 2) return;
            var below = ElementAt(Reflect.GetMember(state, "_currentRooms"), dd - 2);
            if (below == null) return;
            ReplayRecorder.Line("room_resume")
                ?.Set("kind", RoomKind(below))
                .Set("depth", dd - 1)
                .Set("id", Ids.Bare(Reflect.GetString(Reflect.GetMember(below, "CanonicalEvent"), "Id"))
                           ?? Ids.Bare(Reflect.GetString(below, "ModelId")))
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void MapRoomEntered(object __0, bool __1)
    {
        try
        {
            if (__1) return;
            ReplayRecorder.Line("map_room")
                ?.Set("act", Reflect.GetMember(__0, "CurrentActIndex") is int a ? a + 1 : (int?)null)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void BossSwapped(object __0, object __1)
    {
        try
        {
            if (Reflect.GetString(__1, "RoomType") != "Boss") return;
            var act = Reflect.GetMember(__0, "Act");
            var prev = Ids.Bare(Reflect.GetString(Reflect.GetMember(act, "BossEncounter"), "Id"));
            var boss = Ids.Bare(Reflect.GetString(__1, "Id"));
            if (boss == null || boss == prev) return;
            ReplayRecorder.Line("boss_swap")
                ?.Set("act", Reflect.GetMember(__0, "CurrentActIndex") is int a ? a + 1 : (int?)null)
                .Set("boss", boss)
                .Set("prev", prev)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void QuestAdded(object __instance, object __0) => QuestChanged("add", __instance, __0);
    private static void QuestRemoved(object __instance, object __0) => QuestChanged("remove", __instance, __0);

    private static void QuestChanged(string op, object point, object model)
    {
        try
        {
            if (_mapPoints == null || !_mapPoints.Contains(point)) return;
            ReplayRecorder.Line("quest")
                ?.Set("op", op)
                .Set("coord", Coord(Reflect.GetMember(point, "coord")))
                .Set("id", Ids.Bare(Reflect.GetString(model, "Id")))
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static readonly ConditionalWeakTable<object, object> MoveOwners = new();

    private static void MoveRolled(object __result, object __1)
    {
        try
        {
            if (__result == null || __1 == null) return;
            MoveOwners.Remove(__result);
            MoveOwners.Add(__result, __1);
            if (IntentsShownFor(Reflect.GetMember(__1, "CombatState")))
                EmitIntent(__1, __result, "roll");
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void MovePerformed(object __instance)
    {
        try
        {
            if (!MoveOwners.TryGetValue(__instance, out var owner)) return;
            var intents = IntentTypes(__instance);
            ReplayRecorder.Line("move")
                ?.Set("src", CreatureRef(owner))
                .Set("src_cid", CreatureSlots.Maybe(owner))
                .Set("id", Reflect.GetString(__instance, "StateId"))
                .Set("intents", intents.Count > 0 ? intents : null)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static string CreatureRef(object? creature)
        => creature == null ? "effect"
            : Reflect.GetMember(creature, "IsPlayer") is true ? "player"
            : Ids.Bare(Reflect.GetString(creature, "ModelId")) ?? "unknown";

    private static int? IntOf(object? target, string name)
        => Reflect.GetMember(target, name) is int i ? i : (int?)null;

    private static List<string>? DamageProps(object? props)
    {
        var raw = props?.ToString();
        if (string.IsNullOrEmpty(raw) || raw == "0") return null;
        var names = raw.Split(',').Select(x => x.Trim().ToLowerInvariant())
                       .Where(x => x.Length > 0).ToList();
        return names.Count > 0 ? names : null;
    }

    private static string? _combatId;
    private static Dictionary<string, int>? _floorEncounters;
    private static string? _combatFloorKey;

    private static int? _hpLostInCombat;

    private static Dictionary<int, int>? _selectByInstance;
    private static List<int>? _selected;

    private static int _selectDecision;
    private static string? _selectDecisionType;
    private static object? _selectPlayer;

    private static void RestoreLostPatches()
    {
        try
        {
            foreach (var lost in HookPatcher.Restore())
                ReplayRecorder.Line("hook_lost")
                    ?.Set("method", lost.Method)
                    .Set("hook", lost.Patch)
                    .Set("owners", lost.Owners.Count > 0 ? lost.Owners : null)
                    .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void CombatStart(object __1)
    {
        try
        {
            ReplayRecorder.ResetFaults();
            RestoreLostPatches();
            _combatWon = false;
            _extraTurnPending = null;
            _doomed.Clear();
            CardCosts.Reset();

            var line = ReplayRecorder.Line("combat_start");
            if (line == null) return;

            var encounter = Ids.Bare(Reflect.GetString(Reflect.GetMember(__1, "Encounter"), "Id"));
            var floorKey = ReplayRecorder.FloorKey;
            if (floorKey != _combatFloorKey)
            {
                _combatFloorKey = floorKey;
                _floorEncounters = new Dictionary<string, int>();
            }
            var key = encounter ?? "unknown";
            var seen = (_floorEncounters ??= new Dictionary<string, int>())
                .TryGetValue(key, out var prior) ? prior : 0;
            _floorEncounters[key] = seen + 1;
            _combatId = seen == 0 ? $"{floorKey}:{key}" : $"{floorKey}:{key}#{seen}";

            _hpLostInCombat = 0;

            var enemies = new List<ReplayLine>();
            var i = 0;
            foreach (var e in Enumerate(Reflect.GetMember(__1, "Enemies")))
                enemies.Add(CreatureEntry(new ReplayLine("e").Set("i", i++), e));

            List<ReplayLine>? allies = null;
            if (Reflect.GetMember(__1, "Allies") is IEnumerable allySeq)
            {
                allies = new List<ReplayLine>();
                foreach (var a in Enumerate(allySeq))
                    if (Reflect.GetMember(a, "IsPlayer") is false)
                        allies.Add(CreatureEntry(new ReplayLine("a"), a));
            }
            line.Set("combat_id", _combatId)
                .Set("attempt_id", ReplayRecorder.AttemptId)
                .Set("encounter", encounter)
                .Set("rng_state", RngState.Read())
                .Set("enemies", enemies)
                .Set("allies", allies)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void CombatEnd(object __1) => EmitCombatEnd(__1, won: true);

    private static void PlayerTurnStart(object __0, object __2)
    {
        try
        {
            var extra = TakeExtraTurnMark(__2);
            ReplayRecorder.Line("turn")
                ?.Set("combat_id", _combatId)
                .Set("attempt_id", _combatId == null ? (int?)null : ReplayRecorder.AttemptId)
                .Set("n", TurnNumberOf(__2))
                .Set("round", RoundOf(__0))
                .Set("extra", extra ? (bool?)true : null)
                .Set("side", "player")
                .Who(__2)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void SideTurnStart(object __0, object __1)
    {
        try
        {
            var side = __1?.ToString()?.ToLowerInvariant();
            if (side == "player") return;
            ReplayRecorder.Line("turn")
                ?.Set("combat_id", _combatId)
                .Set("attempt_id", _combatId == null ? (int?)null : ReplayRecorder.AttemptId)
                .Set("n", LocalTurnNumber(__0))
                .Set("round", RoundOf(__0))
                .Set("side", side)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void TurnEnd(object __0, object __1)
    {
        try
        {
            ReplayRecorder.Line("end_turn")
                ?.Set("n", LocalTurnNumber(__0))
                .Set("round", RoundOf(__0))
                .Set("side", __1?.ToString()?.ToLowerInvariant())
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static bool _combatWon;

    private static List<object>? _extraTurnPending;

    private static Delegate? _onCombatEnded;
    private static Delegate? _onCombatWon;

    private static void ExtraTurnTaken(object __1)
    {
        try
        {
            if (__1 == null) return;
            (_extraTurnPending ??= new List<object>()).Add(__1);
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static readonly ConditionalWeakTable<object, string> KilledBy = new();
    private static readonly ConditionalWeakTable<object, string> DamagedBy = new();

    private static void KillStarting(object __0)
    {
        try
        {
            if (CallerId() is not { } by) return;
            foreach (var c in Enumerate(__0))
            {
                KilledBy.Remove(c);
                KilledBy.Add(c, by);
            }
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void DamageStarting(object __1, object? __4, object? __5)
    {
        try
        {
            if (__4 != null || __5 != null) return;
            if (CallerId() is not { } by) return;
            foreach (var item in Enumerate(__1))
            {
                // v0.114 passes DamageTargetData { target, ... }; earlier, the creature itself.
                var t = item.GetType().Name == "DamageTargetData" ? Reflect.GetMember(item, "target") : item;
                if (t == null) continue;
                DamagedBy.Remove(t);
                DamagedBy.Add(t, by);
            }
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static string? CallerId()
    {
        var owner = CallerOf("MegaCrit.Sts2.Core.Commands.CreatureCmd", out _);
        if (owner == null) return null;
        var name = owner.Name;
        var sb = new System.Text.StringBuilder(name.Length + 8);
        for (var i = 0; i < name.Length; i++)
        {
            if (i > 0 && char.IsUpper(name[i]) && !char.IsUpper(name[i - 1])) sb.Append('_');
            sb.Append(char.ToUpperInvariant(name[i]));
        }
        return sb.ToString();
    }

    // Hook.AfterDeath(runState, combatState, creature, [source,] wasRemovalPrevented, animLength):
    // v0.114 inserted the CardModel? source, so the bool is read from the arguments rather than
    // bound by position (binding `bool __3` to a CardModel made Harmony emit an invalid program).
    private static void CreatureDied(object __2, object[] __args)
    {
        bool? __3 = null;
        for (var i = 3; i < __args.Length; i++)
            if (__args[i] is bool b) { __3 = b; break; }
        try
        {
            ReplayRecorder.Line("death")
                ?.Set("tgt", CreatureRef(__2))
                .Set("tgt_cid", CreatureSlots.Maybe(__2))
                .SetFlag("removal_prevented", __3 == true)
                .Set("cause", _doomed.Contains(__2) ? "doom"
                    : Reflect.GetMember(__2, "IsPlayer") is not true ? null
                    : RunWon ? "run_won"
                    // RunManager.AbandonInternal sets IsAbandoned, then kills every player
                    // (GuaranteeKillAllPlayers), on the host and on every client.
                    : _runManagerProp != null && Reflect.GetMember(Reflect.Read(_runManagerProp), "IsAbandoned") is true
                        ? "run_abandoned" : null)
                .Set("killed_by", KilledBy.TryGetValue(__2, out var by) ? by : null)
                .WhoCreature("tgt", __2)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void CombatWonEvent(object room) => _combatWon = true;

    // ---- v10 action stream (see docs/replay-journal-v10.md, "Action stream") ----

    private static IEnumerable? StreamPlayers()
        => Reflect.GetMember(Core.Sts2Access.LiveRunState, "Players") as IEnumerable;

    // Written in co-op only, like every other v10 co-op row; a solo journal is unchanged.
    private static bool StreamOn(IEnumerable? players)
    {
        if (players == null) return false;
        var n = 0;
        foreach (var _ in players) if (++n > 1) return true;
        return false;
    }

    private static object? PlayerOfNetId(IEnumerable? players, ulong netId)
    {
        if (players == null) return null;
        foreach (var p in players)
        {
            var id = Reflect.GetMember(p, "NetId");
            try { if (id != null && Convert.ToUInt64(id) == netId) return p; }
            catch { }
        }
        return null;
    }

    private static ReplayLine OwnedBy(ReplayLine line, IEnumerable? players, ulong netId)
    {
        var me = LocalPlayer.NetId;
        return CoopRows.Owner(line, true, me is { } local ? local == netId : (bool?)null,
                              CoopRows.SlotOfNetId(players, netId));
    }

    private static NetActionRows.Context StreamContext(IEnumerable? players) => new()
    {
        SlotOf = id => CoopRows.SlotOfNetId(players, id),
        CombatCard = net =>
        {
            var card = Reflect.Call(net, "ToCardModelOrNull");
            return card == null ? (null, null)
                : (CardInstances.Of(card), Ids.Bare(Reflect.GetString(card, "Id")));
        },
        CardModel = card => (Reflect.GetMember(card, "IsMutable") is true ? CardInstances.Of(card) : (int?)null,
                             Reflect.GetMember(card, "Id")?.ToString()),
    };

    private static long? UIntOf(object? target, string name)
        => Reflect.GetMember(target, name) is uint u ? u : (long?)null;

    private static void StreamGameAction(object __0)
    {
        try
        {
            var players = StreamPlayers();
            if (!StreamOn(players) || __0 == null) return;
            var owner = Reflect.GetMember(__0, "OwnerId") is ulong o ? o : (ulong?)null;
            var actionType = Reflect.GetMember(__0, "ActionType")?.ToString();
            var actionId = UIntOf(__0, "Id");

            if (__0.GetType().Name == "GenericHookGameAction")
            {
                var hook = ReplayRecorder.Line("hook_action")
                    ?.Set("action_id", actionId)
                    .Set("hook_id", UIntOf(__0, "HookId"))
                    .Set("action_type", actionType);
                if (hook == null) return;
                if (owner is { } ho) OwnedBy(hook, players, ho);
                hook.Emit();
                return;
            }

            if (ReplayRecorder.Line("action") is not { } line) return;
            line.Set("action_id", actionId).Set("action_type", actionType);
            if (owner is { } oo) OwnedBy(line, players, oo);
            if (Reflect.GetMember(__0, "RecordableToReplay") is false)
            {
                line.SetFlag("recordable", false).Emit();
                return;
            }
            var net = Reflect.Call(__0, "ToNetAction");
            if (net == null) { line.Emit(); return; }
            var ctx = StreamContext(players);
            line.Set("net_action", NetActionRows.NetActionName(net))
                .Set("args", NetActionRows.Fields(net, ctx));

            // Journal names next to the game's: the card's handle and id, and the target as a
            // creature cid or a player slot.
            if (Reflect.GetMember(net, "card") is { } netCard
                && NetActionRows.Value(netCard, ctx) is Dictionary<string, object?> card)
            {
                line.Set("c", card.TryGetValue("c", out var c) ? c : null)
                    .Set("id", card.TryGetValue("id", out var id) ? id : null);
            }
            if (Reflect.GetMember(net, "targetId") is uint targetId && owner is { } to)
            {
                var creature = Reflect.GetMember(PlayerOfNetId(players, to), "Creature");
                var target = Reflect.CallWith(Reflect.GetMember(creature, "CombatState"), "GetCreature", targetId);
                if (target != null)
                    line.Set("target_cid", CreatureSlots.Maybe(target)).WhoCreature("target", target);
            }
            line.Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void StreamActionResume(object __instance, uint __0)
    {
        try
        {
            if (!StreamOn(StreamPlayers())) return;
            // The game raises ActionResumed just before it gives the resumed action a new id
            // (ActionQueueSet.ResumeActionWithoutSynchronizing), so the queue's next id is that new id. It uses up
            // one action id, which is why action ids skip one after each resume.
            var next = Reflect.GetMember(Reflect.GetMember(__instance, "_actionQueueSet"), "NextActionId");
            ReplayRecorder.Line("action_resume")?.Set("action_id", (long)__0)
                .Set("new_action_id", next is uint n ? (object)(long)n : null).Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void StreamPlayerChoice(object __0, uint __1, object __2)
    {
        try
        {
            var players = StreamPlayers();
            if (!StreamOn(players)) return;
            if (ReplayRecorder.Line("choice") is not { } line) return;
            var result = __2 == null ? null : NetActionRows.Fields(__2, StreamContext(players));
            line.Set("choice_id", (long)__1)
                .Set("choice_type", result != null && result.TryGetValue("type", out var t) ? t : null)
                .Set("result", result)
                .Who(__0)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void StreamChecksum(object __0, string __1)
    {
        try
        {
            if (!StreamOn(StreamPlayers())) return;
            ReplayRecorder.Line("checksum")
                ?.Set("checksum_id", UIntOf(__0, "id"))
                .Set("checksum", UIntOf(__0, "checksum"))
                .Set("context", __1)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    // The game's replay start point (RunManager calls RecordInitialState at each map point entry):
    // the id counters a replayer must fast-forward to before feeding the rows that follow.
    private static void StreamIds(object __instance) => EmitIds(__instance, null);

    /// <summary>
    /// After a save is loaded the game's id counters start again (the next action is 0), but a host that loads a
    /// co-op save goes straight into the saved room without RunManager.EnterMapPointInternal, so the game records no
    /// start point. Called right after the journal's <c>resume</c> row, this writes the counters as they are then,
    /// marked <c>at: "resume"</c>. A joiner gets another row when it enters the map point; the later one wins.
    /// </summary>
    internal static void StreamIdsAtResume()
    {
        try
        {
            var mgr = Reflect.GetStatic(HookPatcher.FindType("MegaCrit.Sts2.Core.Runs.RunManager"), "Instance");
            if (Reflect.GetMember(mgr, "CombatReplayWriter") is { } writer) EmitIds(writer, "resume");
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void EmitIds(object __instance, string? at)
    {
        try
        {
            var players = StreamPlayers();
            if (!StreamOn(players)) return;
            var queues = Reflect.GetMember(__instance, "_actionQueueSet");
            var sync = Reflect.GetMember(__instance, "_actionQueueSynchronizer");
            var choices = Reflect.GetMember(__instance, "_playerChoiceSynchronizer");
            var rewards = Reflect.GetMember(__instance, "_rewardsSetSynchronizer");
            var checksums = Reflect.GetMember(__instance, "_checksumTracker");
            var ctx = StreamContext(players);
            ReplayRecorder.Line("replay_ids")
                ?.Set("next_action_id", UIntOf(queues, "NextActionId"))
                .Set("next_hook_id", UIntOf(sync, "NextHookId"))
                .Set("next_checksum_id", UIntOf(checksums, "NextId"))
                .Set("choice_ids", NetActionRows.Value(Reflect.GetMember(choices, "ChoiceIds"), ctx))
                .Set("reward_ids", NetActionRows.Value(Reflect.Call(rewards, "GetNextRewardIds"), ctx))
                .Set("at", at)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void RunEnding(object __instance, bool __0)
    {
        try
        {
            if (!__0 || RunWon || Reflect.GetMember(__instance, "HasRunEnded") is true) return;
            RunWon = true;
            foreach (var p in Enumerate(Reflect.GetMember(Reflect.GetMember(__instance, "State"), "Players")))
                if (Reflect.GetMember(Reflect.GetMember(p, "Creature"), "CurrentHp") is int hp)
                    _hpAtWin[p] = hp;
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void CombatEndedEvent(object room)
    {
        try
        {
            EmitCombatEnd(Reflect.GetMember(room, "CombatState"), _combatWon);
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void EmitCombatEnd(object? combatState, bool won)
    {
        try
        {
            if (_combatId == null) return;
            ReplayRecorder.Line("combat_end")
                ?.Set("result", won ? "victory" : "loss")
                .Set("combat_id", _combatId)
                .Set("attempt_id", ReplayRecorder.AttemptId)
                .Set("turns", LocalTurnNumber(combatState))
                .Set("rounds", RoundOf(combatState))
                .Set("hp_lost_total", _hpLostInCombat)
                .Emit();
            _combatId = null;
            _hpLostInCombat = null;
            _extraTurnPending = null;
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void BindCombatEndEvents()
    {
        var type = HookPatcher.FindType("MegaCrit.Sts2.Core.Combat.CombatManager");
        var instance = Reflect.GetStatic(type, "Instance");
        if (type == null || instance == null)
        {
            MainFile.Logger.Info("replay-hooks: CombatManager.Instance not found; "
                                 + "combat_end will not fire on a loss");
            return;
        }
        _onCombatEnded = Rebind(type, instance, "CombatEnded", nameof(CombatEndedEvent), _onCombatEnded);
        _onCombatWon = Rebind(type, instance, "CombatWon", nameof(CombatWonEvent), _onCombatWon);
    }

    private static Delegate? Rebind(Type type, object instance, string eventName,
                                    string handlerName, Delegate? installed)
    {
        try
        {
            var evt = type.GetEvent(eventName, BindingFlags.Public | BindingFlags.Instance);
            if (evt?.EventHandlerType == null)
            {
                MainFile.Logger.Info($"replay-hooks: CombatManager.{eventName} not found");
                return null;
            }
            if (installed != null) evt.RemoveEventHandler(instance, installed);
            var handler = typeof(ReplayHooks).GetMethod(
                handlerName, BindingFlags.NonPublic | BindingFlags.Static);
            if (handler == null) return null;
            var d = Delegate.CreateDelegate(evt.EventHandlerType, handler);
            evt.AddEventHandler(instance, d);
            return d;
        }
        catch (Exception e)
        {
            MainFile.Logger.Info(
                $"replay-hooks: subscribing to CombatManager.{eventName} failed: {e.Message}");
            return null;
        }
    }

    private static int? RoundOf(object? combatState)
    {
        var n = Reflect.GetInt(combatState, "RoundNumber", 0);
        return n > 0 ? n : (int?)null;
    }

    private static int? TurnNumberOf(object? player)
    {
        var pcs = Reflect.GetMember(player, "PlayerCombatState");
        if (pcs == null) return null;
        var n = Reflect.GetInt(pcs, "TurnNumber", 0);
        return n > 0 ? n : (int?)null;
    }

    private static int? LocalTurnNumber(object? combatState)
    {
        var players = Enumerate(Reflect.GetMember(combatState, "Players")).ToList();
        if (players.Count == 0) return null;
        var me = players.FirstOrDefault(p => LocalPlayer.IsLocalPlayer(p))
                 ?? (players.Count == 1 ? players[0] : null);
        return TurnNumberOf(me);
    }

    private static bool TakeExtraTurnMark(object? player)
    {
        var pending = _extraTurnPending;
        if (pending == null || player == null) return false;
        for (var i = 0; i < pending.Count; i++)
        {
            if (!ReferenceEquals(pending[i], player)) continue;
            pending.RemoveAt(i);
            return true;
        }
        return false;
    }

    private static void CardPlayed(object __0, object __1)
    {
        try
        {
            var card = Reflect.GetMember(__1, "Card");
            var target = Reflect.GetMember(__1, "Target");
            var play = ReplayRecorder.Line("play");
            if (play == null) return;
            play.Set("c", CardInstances.Of(card))
                .Set("id", Ids.Bare(Reflect.GetString(card, "Id")))
                .Set("up", Reflect.GetInt(card, "CurrentUpgradeLevel", 0))
                .Set("target", target == null ? null : Ids.Bare(Reflect.GetString(target, "ModelId")))
                .SetFlag("auto", Reflect.GetBool(__1, "IsAutoPlay"))
                .Set("play_index", Reflect.GetInt(__1, "PlayIndex", 0))
                .Set("play_count", Reflect.GetInt(__1, "PlayCount", 1))
                .Set("turn", Reflect.GetInt(__0, "RoundNumber", 0));
            try
            {
                var origin = CardInstances.DeckIdOf(card);
                play.Set("deck_c", origin > 0 ? origin : (int?)null)
                    .Set("target_cid", CreatureSlots.Maybe(target))
                    .WhoCreature("target", target);
            }
            catch (Exception e) { ReplayRecorder.Fault(e); }
            try
            {
                var resources = Reflect.GetMember(__1, "Resources");
                var energyCost = Reflect.GetMember(card, "EnergyCost");
                var xValue = Reflect.GetBool(energyCost, "CostsX")
                    ? Reflect.GetMember(energyCost, "CapturedXValue") as int?
                    : null;
                var keywords = _keywordsResolved
                    ? Enumerate(Reflect.GetMember(card, "Keywords"))
                          .Select(k => k.ToString()!.ToLowerInvariant()).ToList()
                    : null;
                play.Set("cost_paid", Reflect.GetInt(resources, "EnergySpent", -1))
                    .Set("cost_value", Reflect.GetMember(resources, "EnergyValue") as int?)
                    .Set("stars_paid", Reflect.GetInt(resources, "StarsSpent", 0))
                    .Set("stars_value", Reflect.GetMember(resources, "StarValue") as int?)
                    .Set("x_value", xValue)
                    .Set("result_pile",
                         Reflect.GetMember(__1, "ResultPile")?.ToString()?.ToLowerInvariant())
                    .Set("keywords", keywords is { Count: > 0 } ? keywords : null);
            }
            catch (Exception e) { ReplayRecorder.Fault(e); }
            play.Who(CardOwner(card)).Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void CardDrawn(object __2, bool __3) => CardMove("draw", __2, "turn_start", __3);
    private static void CardDiscarded(object __2) => CardMove("discard", __2);

    private static void CardExhausted(object __2, bool __3)
        => CardMove("exhaust", __2, "ethereal", __3);

    private static void CardMove(string kind, object card, string? reason = null, bool value = false)
    {
        try
        {
            var line = ReplayRecorder.Line(kind);
            if (line == null) return;
            line.Set("c", CardInstances.Of(card))
                .Set("id", Ids.Bare(Reflect.GetString(card, "Id")));
            if (reason != null) line.SetFlag(reason, value);
            try
            {
                var origin = CardInstances.DeckIdOf(card);
                line.Set("deck_c", origin > 0 ? origin : (int?)null);
            }
            catch (Exception e) { ReplayRecorder.Fault(e); }
            line.Who(CardOwner(card)).Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static Type? _costModifiers;

    private static void HandCostsSampled(object __instance)
    {
        try
        {
            if (_costModifiers == null || !ReplayRecorder.Active) return;
            if (Reflect.GetMember(Reflect.GetMember(__instance, "Hand"), "Cards") is not IEnumerable hand) return;
            var all = Enum.ToObject(_costModifiers, -1);
            var none = Enum.ToObject(_costModifiers, 0);
            foreach (var card in hand)
            {
                var energy = Reflect.GetMember(card, "EnergyCost");
                if (energy == null || Reflect.GetBool(energy, "CostsX")) continue;
                if (Reflect.CallWith(energy, "GetWithModifiers", all) is not int cost) continue;
                if (Reflect.CallWith(energy, "GetWithModifiers", none) is not int baseCost) continue;
                if (baseCost < 0) continue;
                var instance = CardInstances.Of(card);
                if (!CardCosts.Changed(instance, baseCost, cost)) continue;
                ReplayRecorder.Line("cost")
                    ?.Set("c", instance)
                    .Set("id", Ids.Bare(Reflect.GetString(card, "Id")))
                    .Set("cost", cost)
                    .Set("base", baseCost)
                    .Emit();
            }
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void CardCloned(object __0, object __result)
    {
        try { CardInstances.LinkClone(__0, __result); } catch { }
    }

    private static void CardGenerated(object __1)
    {
        try
        {
            var origin = CardInstances.DeckIdOf(__1);
            ReplayRecorder.Line("generate")
                ?.Set("c", CardInstances.Of(__1))
                .Set("deck_c", origin > 0 ? origin : (int?)null)
                .Set("id", Ids.Bare(Reflect.GetString(__1, "Id")))
                .Who(CardOwner(__1))
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void Shuffled(object __2)
    {
        try
        {
            var cards = Reflect.GetMember(
                Reflect.GetMember(Reflect.GetMember(__2, "PlayerCombatState"), "DrawPile"),
                "Cards");
            ReplayRecorder.Line("shuffle")
                ?.Who(__2, legacy: true)
                .Set("n_draw", cards == null ? (int?)null : Enumerate(cards).Count())
                .Set("order_c", PileOrder(cards))
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static Type? _autoPlayType;

    private static List<int>? PileOrder(object? cards)
        => cards is IEnumerable ? Enumerate(cards).Select(CardInstances.Of).ToList() : null;

    private static void HandFlushed(object __1, object __3, object __4)
    {
        try
        {
            ReplayRecorder.Line("flush")
                ?.Who(__1, legacy: true)
                .Set("flushed_c", PileOrder(__3))
                .Set("retained_c", PileOrder(__4))
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void OpeningDrawOrder(object __1)
    {
        try
        {
            var players = Enumerate(Reflect.GetMember(__1, "Players")).ToList();
            var me = players.FirstOrDefault(p => LocalPlayer.IsLocalPlayer(p))
                     ?? (players.Count == 1 ? players[0] : null);
            if (me == null) return;
            EmitDrawOrder(me);
            // v10: in co-op the teammate's opening order too, after the local one.
            if (!LocalPlayer.IsCoop) return;
            foreach (var p in players)
                if (!ReferenceEquals(p, me)) EmitDrawOrder(p);
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void EmitDrawOrder(object player)
    {
        var cards = Reflect.GetMember(
            Reflect.GetMember(Reflect.GetMember(player, "PlayerCombatState"), "DrawPile"), "Cards");
        var order = PileOrder(cards);
        if (order == null) return;
        var deck = Enumerate(cards).Select(CardInstances.DeckIdOf).ToList();
        ReplayRecorder.Line("draw_order")
            ?.Set("order_c", order)
            .Set("order_deck_c", deck.Contains(0) ? null : deck)
            .Who(player)
            .Emit();
    }

    private static void CardAfflicted(object __1, decimal __2, object? __result)
    {
        try
        {
            if (__result is not System.Threading.Tasks.Task { IsCompletedSuccessfully: true } done) return;
            var applied = Reflect.GetMember(done, "Result");
            if (applied == null || __1 == null) return;
            if (!LiveCards.Record(__1)) return;
            var origin = CardInstances.DeckIdOf(__1);
            ReplayRecorder.Line("afflict")
                ?.Set("c", CardInstances.Of(__1))
                .Set("deck_c", origin > 0 ? origin : (int?)null)
                .Set("id", Ids.Bare(Reflect.GetString(__1, "Id")))
                .Set("affliction", Ids.Bare(Reflect.GetString(applied, "Id")))
                .Set("amount", (int)__2)
                .Set("amount_total", Reflect.GetMember(applied, "Amount") as int?)
                .Who(Reflect.GetMember(__1, "Owner"), legacy: true)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void AfflictionCleared(object __0)
    {
        try
        {
            var affliction = Reflect.GetMember(__0, "Affliction");
            if (affliction == null) return;
            if (!LiveCards.Record(__0)) return;
            var origin = CardInstances.DeckIdOf(__0);
            ReplayRecorder.Line("unafflict")
                ?.Set("c", CardInstances.Of(__0))
                .Set("deck_c", origin > 0 ? origin : (int?)null)
                .Set("id", Ids.Bare(Reflect.GetString(__0, "Id")))
                .Set("affliction", Ids.Bare(Reflect.GetString(affliction, "Id")))
                .Set("amount", Reflect.GetMember(affliction, "Amount") as int?)
                .Who(Reflect.GetMember(__0, "Owner"), legacy: true)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static object? _vetoedCard;
    private static object? _vetoPreventer;
    private static int _vetoAutoType;

    private static void PlayRefused(bool __result, object __1, object? __2, int __3)
    {
        if (__result || __3 == 0) return;
        _vetoedCard = __1;
        _vetoPreventer = __2;
        _vetoAutoType = __3;
    }

    private static void AutoPlayDeclined(object __1)
    {
        try
        {
            var vetoed = ReferenceEquals(__1, _vetoedCard);
            var reason = Enumerate(Reflect.GetMember(__1, "Keywords"))
                             .Any(k => k?.ToString() == "Unplayable") ? "unplayable"
                : vetoed ? "blocked"
                : "no_target";
            if (vetoed) _vetoedCard = null;
            var blocked = reason == "blocked";
            var kind = blocked && _autoPlayType != null ? Enum.GetName(_autoPlayType, _vetoAutoType) : null;
            var origin = CardInstances.DeckIdOf(__1);
            ReplayRecorder.Line("play_blocked")
                ?.Set("c", CardInstances.Of(__1))
                .Set("deck_c", origin > 0 ? origin : (int?)null)
                .Set("id", Ids.Bare(Reflect.GetString(__1, "Id")))
                .Set("up", Reflect.GetInt(__1, "CurrentUpgradeLevel", 0))
                .Set("reason", reason)
                .Set("preventer", blocked ? Ids.Bare(Reflect.GetString(_vetoPreventer, "Id")) : null)
                .Set("auto_type", kind?.ToLowerInvariant())
                .Who(Reflect.GetMember(__1, "Owner"), legacy: true)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void DamageGiven(object __1, object __2, object __3, object __4, object __5, object __6)
    {
        try
        {
            var dealerIsPlayer = Reflect.GetMember(__2, "IsPlayer") is true;
            var targetIsPlayer = Reflect.GetMember(__5, "IsPlayer") is true;
            // v10: in co-op only the local player's death ends this journal as a death; a teammate is
            // revived and the run carries on.
            if (targetIsPlayer && Reflect.GetBool(__3, "WasTargetKilled")
                && (!LocalPlayer.IsCoop || LocalPlayer.IsLocalCreature(__5))) PlayerDied = true;
            if (targetIsPlayer && _hpLostInCombat is { } lost)
                _hpLostInCombat = lost + Reflect.GetInt(__3, "UnblockedDamage", 0);
            var hit = ReplayRecorder.Line("hit");
            if (hit == null)
            {
                TakeDamageFrame(__1, __5, __2, __6);
                return;
            }
            hit.Set("src", dealerIsPlayer ? "player"
                        : __2 == null ? "effect" : Ids.Bare(Reflect.GetString(__2, "ModelId")))
                .Set("dst", targetIsPlayer ? "player" : Ids.Bare(Reflect.GetString(__5, "ModelId")))
                .Set("dmg", Reflect.GetInt(__3, "UnblockedDamage", 0))
                .Set("blocked", Reflect.GetInt(__3, "BlockedDamage", 0))
                .Set("overkill", IntOf(__3, "OverkillDamage") is int over && over > 0 ? over : (int?)null)
                .Set("full_block", Reflect.GetMember(__3, "WasFullyBlocked") is true ? true : (bool?)null)
                .SetFlag("killed", Reflect.GetBool(__3, "WasTargetKilled"))
                .Set("card", __6 == null ? null : Ids.Bare(Reflect.GetString(__6, "Id")));
            try
            {
                var why = TakeDamageFrame(__1, __5, __2, __6);
                hit.Set("src_cid", CreatureSlots.Maybe(__2))
                    .Set("dst_cid", CreatureSlots.Maybe(__5))
                    .Set("dmg_type", DamageProps(__4))
                    .Set("effect", __2 == null && __6 == null && DamagedBy.TryGetValue(__5, out var by) ? by : null)
                    .Set("atk", AttackIdFor(__1, __2, __6, __4))
                    .Set("mods", why?.Mods)
                    .Set("hp_mods", why?.HpMods)
                    .WhoCreature("src", __2)
                    .WhoCreature("dst", __5);
            }
            catch (Exception e) { ReplayRecorder.Fault(e); }
            hit.Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void DamageReceived(object __2, object __3, object __4, object __5)
    {
        try
        {
            if (__2 != null) return;
            if (Reflect.GetMember(__3, "IsPlayer") is not true) return;
            ReplayRecorder.Line("hp_loss")
                ?.Set("dmg", Reflect.GetInt(__4, "UnblockedDamage", 0))
                .Set("blocked", Reflect.GetInt(__4, "BlockedDamage", 0))
                .Set("overkill", IntOf(__4, "OverkillDamage") is int over && over > 0 ? over : (int?)null)
                .Set("dmg_type", DamageProps(__5))
                .WhoCreature("dst", __3)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void PowerChanged(object __2, decimal __3, object __4)
    {
        try
        {
            var owner = Reflect.GetMember(__2, "Owner");
            var line = ReplayRecorder.Line("power");
            if (line == null) return;
            var src = CreatureRef(__4);
            var landed = (int)__3;
            line.Set("src", src)
                .Set("src_cid", CreatureSlots.Maybe(__4))
                .Set("id", Ids.Bare(Reflect.GetString(__2, "Id")))
                .Set("n", landed)
                .Set("amount", AmountOf(__2))
                .Set("n_intended", IntendedAmount(__2, src) is { } asked && asked != landed
                        ? asked : (int?)null)
                .Set("tgt", Ids.Bare(Reflect.GetString(owner, "ModelId")))
                .Set("tgt_cid", CreatureSlots.Maybe(owner))
                .WhoCreature("src", __4)
                .WhoCreature("tgt", owner);
            StampInstance(line, __2);
            line.Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void PowerChanging(object __1, decimal __2, object __4, object __5)
    {
        try
        {
            if (__1 == null) return;
            Intents.Remove(__1);
            Intents.Add(__1, new Intent
            {
                Amount = (int)__2,
                Src = CreatureRef(__4),
                SrcCid = CreatureSlots.Maybe(__4),
                Card = __5 == null ? null : Ids.Bare(Reflect.GetString(__5, "Id")),
                SrcCreature = __4,
            });
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void PowerApplied(object __instance, object __0, decimal __1)
    {
        try
        {
            if (__1 != 0m) return;
            EmitNegated(__instance, __0, Reflect.GetMember(__instance, "Applier"), onBoard: false);
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void PowerReceived(object __1, decimal __2, object __3)
    {
        try
        {
            if ((int)__2 != 0) return;
            EmitNegated(__1, Reflect.GetMember(__1, "Owner"), __3, onBoard: true);
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void EmitNegated(object? power, object? target, object? applier, bool onBoard)
    {
        var line = ReplayRecorder.Line("power_negated");
        if (line == null) return;
        Intent? intent = null;
        if (power != null) Intents.TryGetValue(power, out intent);
        line.Set("src", intent?.Src ?? CreatureRef(applier))
            .Set("src_cid", intent?.SrcCid ?? CreatureSlots.Maybe(applier))
            .Set("id", Ids.Bare(Reflect.GetString(power, "Id")))
            .Set("n_intended", intent?.Amount)
            .Set("card", intent?.Card)
            .Set("tgt", Ids.Bare(Reflect.GetString(target, "ModelId")))
            .Set("tgt_cid", CreatureSlots.Maybe(target))
            .WhoCreature("src", intent?.SrcCreature ?? applier)
            .WhoCreature("tgt", target);
        if (onBoard)
        {
            line.Set("amount", AmountOf(power));
            StampInstance(line, power);
        }
        line.Emit();
    }

    private static void PowerRemoved(object __instance)
    {
        try
        {
            if (Reflect.Call(__instance, "ShouldRemoveDueToAmount") is true) return;
            var owner = Reflect.GetMember(__instance, "Owner");
            var line = ReplayRecorder.Line("power_lost");
            if (line == null) return;
            var held = AmountOf(__instance);
            line.Set("id", Ids.Bare(Reflect.GetString(__instance, "Id")))
                .Set("n", held is { } a ? -a : (int?)null)
                .Set("amount", 0)
                .Set("tgt", Ids.Bare(Reflect.GetString(owner, "ModelId")))
                .Set("tgt_cid", CreatureSlots.Maybe(owner))
                .Set("dead", Reflect.GetMember(owner, "IsAlive") is false ? (object)true : null)
                .Set("post_combat", PostCombat())
                .WhoCreature("tgt", owner);
            StampInstance(line, __instance);
            line.Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static int? AmountOf(object? power)
        => Reflect.GetMember(power, "Amount") is int a ? a : (int?)null;

    private static void StampInstance(ReplayLine line, object? power)
    {
        if (power == null) return;
        var instancing = Reflect.GetMember(power, "InstanceType")?.ToString();
        if (instancing == null || instancing == "None") return;
        line.Set("inst", instancing).Set("pid", PowerInstances.Of(power));
    }

    private sealed class Intent
    {
        public int Amount;
        public string Src = "effect";
        public int? SrcCid;
        public string? Card;
        public object? SrcCreature;
    }

    private static readonly ConditionalWeakTable<object, Intent> Intents = new();

    private static int? IntendedAmount(object? power, string src)
    {
        if (power == null) return null;
        return Intents.TryGetValue(power, out var intent) && intent.Src == src
            ? intent.Amount : (int?)null;
    }

    private static Type? _combatManagerType;

    private static object? PostCombat()
    {
        var mgr = Reflect.GetStatic(_combatManagerType, "Instance");
        if (mgr == null) return null;
        return Reflect.GetMember(mgr, "IsInProgress") is false ? (object)true : null;
    }

    private static int? HpOf(object? creature, string name)
        => Reflect.GetMember(creature, name) is int v ? v : (int?)null;

    private static bool? MineCreature(object? creature)
        => Reflect.GetMember(creature, "IsPlayer") is true
            ? Mine(Reflect.GetMember(creature, "Player"))
            : (bool?)null;

    private static void Healed(object __0, decimal __1)
    {
        try
        {
            if (Reflect.GetMember(__0, "IsPlayer") is not true
                && Reflect.GetMember(
                       Reflect.GetStatic(_combatManagerType, "Instance"), "IsEnding") is true)
                return;
            if (__1 <= 0m) return;
            if (HpOf(__0, "CurrentHp") is not int oldHp) return;
            if (HpOf(__0, "MaxHp") is not int max) return;
            var newHp = (int)Math.Min(oldHp + __1, max);
            var d = newHp - oldHp;
            var wasted = (int)Math.Min(__1, 999999999m) - d;
            ReplayRecorder.Line("hp")
                ?.Set("dst", CreatureRef(__0))
                .Set("dst_cid", CreatureSlots.Maybe(__0))
                .Set("d", d)
                .Set("hp", newHp)
                .Set("src", "heal")
                .Set("overheal", wasted > 0 ? wasted : (int?)null)
                .Set("mine", MineCreature(__0)).WhoCreature("dst", __0)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private sealed class AttackFrame
    {
        public object? Command, Attacker, Card, Combat;
        public long? Id;
        public int? Planned;
    }

    private sealed class DamageFrame
    {
        public object? Target, Dealer, Card, Combat;
        public List<string>? Mods, HpMods;
    }

    private sealed class BlockFrame
    {
        public object? Combat, Card;
        public decimal Amount;
        public List<string>? Mods;
    }

    private static readonly List<AttackFrame> OpenAttacks = new();
    private static readonly List<DamageFrame> OpenDamage = new();
    private static readonly List<BlockFrame> OpenBlock = new();
    private static readonly Stack<List<string>?> PendingDamageMods = new();

    private static long _atkNext;
    private static long _atkHigh;

    private static void ResetAttacks()
    {
        OpenAttacks.Clear();
        OpenDamage.Clear();
        OpenBlock.Clear();
        PendingDamageMods.Clear();
        _atkNext = 0;
    }

    private static long? NextAttackId()
    {
        if (_atkNext <= 0)
        {
            var path = ReplayRecorder.CurrentPath;
            if (path == null) return null;
            _atkNext = Math.Max(Math.Max(ReplayJournal.LastSequence(path) + 1, _atkHigh + 1), 1);
        }
        var id = _atkNext++;
        _atkHigh = Math.Max(_atkHigh, id);
        return id;
    }

    private static List<string>? ModelIds(object? models)
    {
        var ids = Enumerate(models)
            .Select(m => Ids.Bare(Reflect.GetString(m, "Id")) ?? "unknown")
            .Distinct().ToList();
        return ids.Count > 0 ? ids : null;
    }

    private static void AttackOpened(object __0, object __1)
    {
        try
        {
            if (__1 == null) return;
            OpenAttacks.RemoveAll(f => !ReferenceEquals(f.Combat, __0));
            if (OpenAttacks.Count > 16) OpenAttacks.Clear();
            OpenAttacks.Add(new AttackFrame
            {
                Command = __1,
                Attacker = Reflect.GetMember(__1, "Attacker"),
                Card = Reflect.GetMember(__1, "ModelSource"),
                Combat = __0,
            });
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void AttackHitCount(object __1, decimal __result)
    {
        try
        {
            var f = OpenAttacks.LastOrDefault(x => ReferenceEquals(x.Command, __1));
            if (f != null) f.Planned = (int)Math.Ceiling(__result);
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static long? AttackIdFor(object combat, object? dealer, object? card, object? props)
    {
        if (OpenAttacks.Count == 0) return null;
        var f = OpenAttacks[^1];
        if (!ReferenceEquals(f.Combat, combat) || !ReferenceEquals(f.Attacker, dealer)
            || !ReferenceEquals(f.Card, card)) return null;
        if (DamageProps(props) is not { } flags || !flags.Contains("move")) return null;
        return f.Id ??= NextAttackId();
    }

    private static void AttackClosed(object __2)
    {
        try
        {
            var at = OpenAttacks.FindLastIndex(x => ReferenceEquals(x.Command, __2));
            if (at < 0) return;
            var f = OpenAttacks[at];
            OpenAttacks.RemoveRange(at, OpenAttacks.Count - at);

            var hits = Enumerate(Reflect.GetMember(__2, "Results")).Count();
            if (hits == 0) return;
            var random = Reflect.GetMember(__2, "IsRandomlyTargeted") is true;
            var shortOfPlan = f.Planned is int planned && planned != hits;
            if (hits == 1 && !random && !shortOfPlan) return;

            ReplayRecorder.Line("attack")
                ?.Set("atk", f.Id)
                .Set("src", CreatureRef(f.Attacker))
                .Set("src_cid", CreatureSlots.Maybe(f.Attacker))
                .Set("card", f.Card == null ? null : Ids.Bare(Reflect.GetString(f.Card, "Id")))
                .Set("hits", hits)
                .Set("hits_planned", shortOfPlan ? f.Planned : null)
                .Set("random", random ? true : (bool?)null)
                .WhoCreature("src", f.Attacker)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void DamageModified(object __3)
    {
        try
        {
            if (PendingDamageMods.Count > 16) PendingDamageMods.Clear();
            PendingDamageMods.Push(ModelIds(__3));
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void DamageLanding(object __2, object __3, object __6, object __7)
    {
        try
        {
            var mods = PendingDamageMods.Count > 0 ? PendingDamageMods.Pop() : null;
            if (__2 == null || __3 == null) return;
            OpenDamage.RemoveAll(f => !ReferenceEquals(f.Combat, __2));
            if (OpenDamage.Count > 32) OpenDamage.Clear();
            OpenDamage.Add(new DamageFrame
            {
                Target = __3, Dealer = __6, Card = __7, Combat = __2, Mods = mods,
            });
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void HpLossModified(object __1, object __2)
    {
        try
        {
            if (__1 == null || OpenDamage.Count == 0) return;
            var f = OpenDamage[^1];
            if (!ReferenceEquals(f.Combat, __1)) return;
            if (ModelIds(__2) is not { } ids) return;
            f.HpMods = f.HpMods == null ? ids : f.HpMods.Union(ids).ToList();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static DamageFrame? TakeDamageFrame(object combat, object target, object? dealer, object? card)
    {
        var at = OpenDamage.FindLastIndex(x => ReferenceEquals(x.Target, target));
        if (at < 0) return null;
        var f = OpenDamage[at];
        if (!ReferenceEquals(f.Combat, combat) || !ReferenceEquals(f.Dealer, dealer)
            || !ReferenceEquals(f.Card, card)) return null;
        OpenDamage.RemoveAt(at);
        return f;
    }

    private static void BlockModified(object __0, decimal __1, object __2, object __4)
    {
        try
        {
            OpenBlock.RemoveAll(f => !ReferenceEquals(f.Combat, __0));
            if (OpenBlock.Count > 16) OpenBlock.Clear();
            OpenBlock.Add(new BlockFrame { Combat = __0, Card = __2, Amount = __1, Mods = ModelIds(__4) });
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static List<string>? TakeBlockMods(object combat, decimal amount, object? card)
    {
        var at = OpenBlock.FindLastIndex(x => ReferenceEquals(x.Combat, combat)
                                              && x.Amount == amount && ReferenceEquals(x.Card, card));
        if (at < 0) return null;
        var mods = OpenBlock[at].Mods;
        OpenBlock.RemoveRange(at, OpenBlock.Count - at);
        return mods;
    }

    private static readonly ConditionalWeakTable<object, object> BlockBeforeClear = new();

    private static void BlockGained(object __0, object __1, decimal __2, object __4)
    {
        try
        {
            var mods = TakeBlockMods(__0, __2, __4);

            BlockRow(__1, (int)__2, "gained")
                ?.Set("card", __4 == null ? null : Ids.Bare(Reflect.GetString(__4, "Id")))
                .Set("mods", mods)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void BlockClearing(object __instance)
    {
        try
        {
            if (__instance == null) return;
            BlockBeforeClear.Remove(__instance);
            if (IntOf(__instance, "Block") is int block && block > 0)
                BlockBeforeClear.Add(__instance, block);
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void BlockCleared(object __1)
    {
        try
        {
            if (__1 == null) return;
            if (!BlockBeforeClear.TryGetValue(__1, out var latched)) return;
            BlockBeforeClear.Remove(__1);
            if (latched is not int had || had <= 0) return;
            if (IntOf(__1, "Block") != 0) return;
            BlockRow(__1, -had, "cleared").Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void BlockClearPrevented(object __1, object __2)
    {
        try
        {
            if (__2 == null) return;
            BlockBeforeClear.Remove(__2);
            BlockRow(__2, null, "prevented")
                ?.Set("by", Ids.Bare(Reflect.GetString(__1, "Id")))
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void BlockBroken(object __2)
    {
        try
        {
            if (__2 == null) return;
            BlockRow(__2, null, "broken").Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void BlockLost(object __instance, decimal __0)
    {
        try
        {
            if (__instance == null || __0 <= 0m) return;
            if (IntOf(__instance, "Block") is not int block || block <= 0) return;
            var removed = (int)Math.Min(__0, block);
            if (removed <= 0) return;
            BlockRow(__instance, -removed, "lost", block - removed).Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static ReplayLine? BlockRow(object creature, int? n, string reason, int? left = null)
        => ReplayRecorder.Line("block")
            ?.Set("src", CreatureRef(creature))
            .Set("src_cid", CreatureSlots.Maybe(creature))
            .Set("n", n)
            .Set("left", left ?? IntOf(creature, "Block"))
            .Set("reason", reason)
            .WhoCreature("src", creature);

    private static void HpChanged(object __1, object __2, decimal __3)
    {
        try
        {
            var d = (int)__3;
            if (d >= 0) return;
            if (__1 != null) return;
            ReplayRecorder.Line("hp")
                ?.Set("dst", CreatureRef(__2))
                .Set("dst_cid", CreatureSlots.Maybe(__2))
                .Set("d", d)
                .Set("hp", HpOf(__2, "CurrentHp"))
                .Set("src", "loss")
                .Set("mine", MineCreature(__2)).WhoCreature("dst", __2)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void MaxHpSet(object __0, decimal __1)
    {
        try
        {
            if (HpOf(__0, "MaxHp") is not int oldMax) return;
            var newMax = (int)Math.Min(Math.Max(0m, __1), 999999999m);
            if (newMax == oldMax) return;
            if (ReplayRecorder.Line("max_hp") is not { } line) return;
            line.Set("dst", CreatureRef(__0))
                .Set("dst_cid", CreatureSlots.Maybe(__0))
                .Set("d", newMax - oldMax)
                .Set("max_hp", newMax);
            if (HpOf(__0, "CurrentHp") is int cur) line.Set("hp", Math.Min(cur, newMax));
            line.Set("mine", MineCreature(__0)).WhoCreature("dst", __0).Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void CurrentHpSet(object __0, decimal __1)
    {
        try
        {
            if (HpOf(__0, "CurrentHp") is not int oldHp) return;
            if (HpOf(__0, "MaxHp") is not int max) return;
            var newHp = (int)Math.Min(__1, max);
            if (newHp == oldHp) return;
            ReplayRecorder.Line("hp")
                ?.Set("dst", CreatureRef(__0))
                .Set("dst_cid", CreatureSlots.Maybe(__0))
                .Set("d", newHp - oldHp)
                .Set("hp", newHp)
                .Set("src", "set")
                .Set("mine", MineCreature(__0)).WhoCreature("dst", __0)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void GoldGained(object __1)
    {
        try
        {
            ReplayRecorder.Line("gold")
                ?.Set("gold", Reflect.GetInt(__1, "Gold", 0))
                .Who(__1, legacy: true)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static int? _goldBefore;
    private static bool _goldShop;
    private static Type? _merchantEntryType;
    private static Type? _cardModelType;

    private static void GoldLosing(object __1)
    {
        _goldBefore = null;
        _goldShop = false;
        try
        {
            _goldBefore = IntOf(__1, "Gold");
            _goldShop = PaidByMerchant();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void GoldLost(object __1, object __2)
    {
        try
        {
            if (_goldBefore is not int before) return;
            _goldBefore = null;
            if (_goldShop) return;
            if (IntOf(__1, "Gold") is not int after || after == before) return;
            ReplayRecorder.Line("gold")
                ?.Set("gold", after)
                .Set("d", after - before)
                .Set("src", __2?.ToString()?.ToLowerInvariant())
                .Who(__1, legacy: true)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static bool PaidByMerchant()
    {
        var owner = CallerOf("MegaCrit.Sts2.Core.Commands.PlayerCmd", out var body);
        if (owner == null) return false;
        if (_merchantEntryType != null && _merchantEntryType.IsAssignableFrom(owner)) return true;
        return owner.Name == "OneOffSynchronizer" && body.StartsWith("<DoMerchantCardRemoval>");
    }

    private static Type? CallerOf(string self, out string body)
    {
        body = "";
        foreach (var frame in new System.Diagnostics.StackTrace(1, false).GetFrames())
        {
            MethodBase? m;
            try { m = Harmony.GetMethodFromStackframe(frame); }
            catch { m = frame.GetMethod(); }
            var t = m?.DeclaringType;
            if (t == null) continue;
            var owner = t.Name.StartsWith("<") && t.DeclaringType != null ? t.DeclaringType : t;
            if (owner == typeof(ReplayHooks) || owner.FullName == self
                || (owner.Namespace?.StartsWith("System") ?? false)) continue;
            body = t.Name;
            return owner;
        }
        return null;
    }

    private static string? _energyTurnMark;
    private static bool? _energyTurnCarry;
    private static int? _energyTurnFrom;
    private static bool _cardPayingEnergy;
    private static bool _cardPayingStars;

    private static void EnergyResetting() { _energyTurnMark = "reset"; }
    private static void EnergyCarrying() { _energyTurnMark = "carry"; }

    private static readonly ConditionalWeakTable<object, object> PaidByPlay = new();

    private static void CardSpending(object __instance)
    {
        try
        {
            PaidByPlay.Remove(__instance);
            if (CallerOf("MegaCrit.Sts2.Core.Models.CardModel", out _)?.Name == "PlayCardAction")
                PaidByPlay.Add(__instance, true);
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void CardEnergyPaying(object __instance, int __0)
        => _cardPayingEnergy = __0 > 0 && PaidByPlay.TryGetValue(__instance, out _);
    private static void CardEnergyPaid() => _cardPayingEnergy = false;
    private static void CardStarsPaying(object __instance, int __0)
    {
        _cardPayingStars = __0 > 0 && PaidByPlay.TryGetValue(__instance, out _);
        PaidByPlay.Remove(__instance);
    }
    private static void CardStarsPaid() => _cardPayingStars = false;

    private static void EnergySet(object __instance, int __0)
    {
        try
        {
            if (_energyTurnMark is { } mark)
            {
                _energyTurnMark = null;
                _energyTurnCarry = mark == "carry";
                _energyTurnFrom = IntOf(__instance, "Energy");
                return;
            }
            if (_cardPayingEnergy) return;
            if (IntOf(__instance, "Energy") is not int old || old == __0) return;
            ReplayRecorder.Line("energy")
                ?.Set("d", __0 - old)
                .Set("energy", __0)
                .Who(Reflect.GetMember(__instance, "_player"), legacy: true)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void EnergyReset(object __1)
    {
        try
        {
            var carry = _energyTurnCarry;
            var from = _energyTurnFrom;
            _energyTurnCarry = null;
            _energyTurnFrom = null;
            var state = Reflect.GetMember(__1, "PlayerCombatState");
            if (IntOf(state, "Energy") is not int energy) return;
            ReplayRecorder.Line("energy")
                ?.Set("src", "turn")
                .Set("n", TurnNumberOf(__1))
                .Set("d", from is int f ? energy - f : (int?)null)
                .Set("energy", energy)
                .Set("max", IntOf(state, "MaxEnergy"))
                .Set("carry", carry)
                .Who(__1, legacy: true)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void StarsModified(int __1, object __2)
    {
        try
        {
            if (_cardPayingStars) return;
            if (IntOf(Reflect.GetMember(__2, "PlayerCombatState"), "Stars") is not int stars) return;
            ReplayRecorder.Line("stars")
                ?.Set("d", __1)
                .Set("stars", stars)
                .Who(__2, legacy: true)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void Forged(decimal __1, object __2, object? __3)
    {
        try
        {
            if (ReplayRecorder.Line("forge") is not { } line) return;
            line.Set("amount", (int)__1)
                .Set("src", Ids.Bare(Reflect.GetString(__3, "Id")))
                .Set("src_c", _cardModelType?.IsInstanceOfType(__3) == true
                    ? CardInstances.Of(__3) : (int?)null);
            var blades = new List<ReplayLine>();
            if (Reflect.GetMember(Reflect.GetMember(__2, "PlayerCombatState"), "AllCards") is IEnumerable all)
            {
                foreach (var card in all)
                {
                    if (card?.GetType().Name != "SovereignBlade" || Reflect.GetMember(card, "IsDupe") is true)
                        continue;
                    var dmg = Reflect.GetMember(Reflect.GetMember(Reflect.GetMember(card, "DynamicVars"),
                        "Damage"), "BaseValue") is decimal d ? (int)d : (int?)null;
                    blades.Add(new ReplayLine("blade").Set("c", CardInstances.Of(card)).Set("dmg", dmg));
                }
                line.Set("blades", blades);
            }
            line.Who(__2, legacy: true).Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static readonly ConditionalWeakTable<object, string> OrbIds = new();
    private static int _nextOrb;
    private static string OrbId(object orb)
        => OrbIds.GetValue(orb, _ => $"{ReplayRecorder.AttemptId}.{System.Threading.Interlocked.Increment(ref _nextOrb)}");

    private sealed class EvokeLatch
    {
        public int? Val;
        public bool Dequeue;
    }
    private static readonly ConditionalWeakTable<object, EvokeLatch> Evoking = new();

    private static void OrbChanneled(object __3) => Orb("orb_channel", __3)?.Emit();

    private static void OrbEvoked(object __2)
    {
        try
        {
            var line = Orb("orb_evoke", __2);
            if (line != null && Evoking.TryGetValue(__2, out var latch))
            {
                Evoking.Remove(__2);
                line.Set("val", latch.Val)
                    .Set("kept", !latch.Dequeue);
            }
            line.Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void OrbEvoking(object __2, bool __3)
    {
        try
        {
            Evoking.AddOrUpdate(__2, new EvokeLatch { Val = OrbValue(__2, "EvokeVal"), Dequeue = __3 });
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void OrbPassive(object __instance)
    {
        try
        {
            Orb("orb_passive", __instance)?.Set("val", OrbValue(__instance, "PassiveVal")).Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static ReplayLine? Orb(string kind, object orb)
    {
        try
        {
            return ReplayRecorder.Line(kind)
                ?.Set("id", Ids.Bare(Reflect.GetString(orb, "Id")))
                .Set("oid", orb == null ? null : OrbId(orb))
                .Who(Reflect.GetMember(orb, "Owner"), legacy: true);
        }
        catch { return null; }
    }

    private static int? OrbValue(object orb, string name)
        => Reflect.GetMember(orb, name) is decimal d ? (int)d : (int?)null;

    private static IEnumerable<Type> OrbTypesWithPassive(Type? orbModel)
    {
        if (orbModel == null) return Array.Empty<Type>();
        Type[] types;
        try { types = orbModel.Assembly.GetTypes(); }
        catch (ReflectionTypeLoadException e) { types = e.Types.Where(t => t != null).ToArray()!; }
        return types.Where(t => !t.IsAbstract && orbModel.IsAssignableFrom(t)
                                && t.GetMethod("Passive", BindingFlags.Public | BindingFlags.Instance
                                                          | BindingFlags.DeclaredOnly) != null);
    }

    private static void CardRewardPopulated(object __instance)
    {
        try
        {
            if (ReplayRecorder.Line("decision") is not { } line) return;
            var generation = 0;
            if (_pendingReroll > 0 && _decision > 0)
            {
                generation = _pendingReroll;
            }
            else
            {
                DemoteDecision();
                _decision = ReplayRecorder.NextDecisionId();
                _decisionOwner = Reflect.GetMember(__instance, "Player");
            }
            _pendingReroll = 0;
            _decisionType = "card_reward";
            _offerIndex = new Dictionary<string, int>();
            _ambiguousOffers = new HashSet<string>();

            var options = new List<ReplayLine>();
            var i = 0;
            foreach (var card in Enumerate(Reflect.GetMember(__instance, "Cards")))
            {
                var offerId = Ids.Bare(Reflect.GetString(card, "Id")) ?? "";
                if (!(_offerIndex ??= new Dictionary<string, int>()).TryAdd(offerId, i))
                    (_ambiguousOffers ??= new HashSet<string>()).Add(offerId);
                options.Add(new ReplayLine("o")
                    .Set("option_index", i++)
                    .Set("option_kind", "card")
                    .Set("option_id", Ids.Bare(Reflect.GetString(card, "Id")))
                    .Set("instance_id", CardInstances.Of(card))
                    .Set("up", Reflect.GetInt(card, "CurrentUpgradeLevel", 0))
                    .SetFlag("presented", true)
                    .SetFlag("selectable", true));
            }

            line.Set("decision_id", _decision)
                .Set("decision_type", _decisionType)
                .Set("source", "reward")
                .Set("offer_generation", generation)
                .Set("n_presented", options.Count)
                .Set("n_selectable", options.Count)
                .SetFlag("decline_available", Reflect.GetBool(__instance, "CanSkip", true))
                .SetFlag("can_reroll", Reflect.GetBool(__instance, "CanReroll"))
                .Set("options", options)
                .Who(Reflect.GetMember(__instance, "Player"))
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void CardRewardSkipped(object __instance)
    {
        try
        {
            // Co-op skips every unopened reward set on leaving the room, and teammates' skips land
            // here too: with no open card reward of that player's, there is no decision to close.
            var player = Reflect.GetMember(__instance, "Player");
            if (LocalPlayer.IsCoop
                && (_decision == 0 || _decisionType != "card_reward" || !OwnsDecision(_decisionOwner, player)))
                return;
            ReplayRecorder.Line("outcome")
                ?.Set("decision_id", _decision)
                .Set("decision_type", _decisionType)
                .Set("outcome", "skip")
                .Who(player)
                .Emit();
            DemoteDecision();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void CardRewardRerolled(object __instance)
    {
        try
        {
            _pendingReroll++;
            ReplayRecorder.Line("outcome")
                ?.Set("decision_id", _decision > 0 ? _decision : (int?)null)
                .Set("decision_type", _decisionType)
                .Set("outcome", "reroll")
                .Set("offer_generation", _pendingReroll - 1)
                .Who(Reflect.GetMember(__instance, "Player"))
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static string SelectKind(object? prefs)
    {
        var key = Reflect.GetString(Reflect.GetMember(prefs, "Prompt"), "LocEntryKey") ?? "";
        if (key.Contains("REMOVE")) return "remove";
        if (key.Contains("UPGRADE")) return "upgrade";
        if (key.Contains("TRANSFORM")) return "transform";
        if (key.Contains("EXHAUST")) return "exhaust";
        if (key.Contains("ENCHANT")) return "enchant";
        if (key.Contains("DISCARD")) return "discard";
        return "unknown";
    }

    private static void DeckSelectOffered(object __0, object __1, object __2)
    {
        try
        {
            var deck = Reflect.GetMember(Reflect.GetMember(__0, "Deck"), "Cards");
            var kind = _pendingDeckKind ?? SelectKind(__1);
            _pendingDeckKind = null;
            OpenSelectOffer("deck_select", kind, __0, __1, Enumerate(deck), __2)
                ?.Set("prompt_key", kind == "unknown" ? PromptKey(__1) : null)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void EnchantSelectOffered(object __0, object __1, int __2, object __3)
    {
        try
        {
            var cards = new List<object>(Enumerate(__0));
            if (cards.Count == 0) return;

            OpenSelectOffer("deck_select", SelectKind(__3), Reflect.GetMember(cards[0], "Owner"),
                            __3, cards, filter: null)
                ?.Set("enchantment", Ids.Bare(Reflect.GetString(__1, "Id")))
                .Set("amount", __2)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static ReplayLine? OpenSelectOffer(string source, string kind, object? player,
                                               object? prefs, IEnumerable<object> cards,
                                               object? filter)
    {
        if (ReplayRecorder.Line("decision") is not { } line) return null;
        FlushSelectOutcome();
        _decision = ReplayRecorder.NextDecisionId();
        _decisionOwner = player;
        _decisionType = source + "_" + kind;

        var selectableCount = 0;
        _selectByInstance = new Dictionary<int, int>();
        _selected = new List<int>();
        _selectDecision = _decision;
        _selectDecisionType = _decisionType;
        _selectPlayer = player;

        var options = new List<ReplayLine>();
        var i = 0;
        foreach (var card in cards)
        {
            var id = CardInstances.Of(card);
            var selectable = filter == null
                || Reflect.CallWith(filter, "Invoke", card) is true;
            if (selectable) selectableCount++;
            if (id != 0) _selectByInstance[id] = i;
            var row = new ReplayLine("o")
                .Set("option_index", i++)
                .Set("option_kind", kind)
                .Set("option_id", Ids.Bare(Reflect.GetString(card, "Id")))
                .Set("instance_id", id)
                .Set("up", Reflect.GetInt(card, "CurrentUpgradeLevel", 0))
                .SetFlag("presented", true)
                .SetFlag("selectable", selectable);
            if (!selectable)
                row.Set("selectable_reason",
                    Reflect.GetBool(card, "IsRemovable", true) ? "filtered" : "eternal");
            options.Add(row);
        }

        return line.Set("decision_id", _decision)
            .Set("decision_type", _decisionType)
            .Set("source", source)
            .Set("select_kind", kind)
            .Set("min_select", Reflect.GetInt(prefs, "MinSelect", 1))
            .Set("max_select", Reflect.GetInt(prefs, "MaxSelect", 1))
            .SetFlag("decline_available", Reflect.GetBool(prefs, "Cancelable"))
            .Set("n_presented", options.Count)
            .Set("n_selectable", selectableCount)
            .Set("gold_on_hand", Reflect.GetInt(player, "Gold", 0))
            .Set("options", options)
            .Who(player);
    }

    private static void SelectionReturned(object __0, object __1)
    {
        try
        {
            var picked = new List<ReplayLine>();
            var joined = false;
            foreach (var card in Enumerate(__1))
            {
                var optionIndex = SelectIndexOf(card);
                if (optionIndex != null) joined = true;
                picked.Add(new ReplayLine("p")
                    .Set("option_index", optionIndex)
                    .Set("c", CardInstances.Of(card))
                    .Set("id", Ids.Bare(Reflect.GetString(card, "Id")))
                    .Set("up", Reflect.GetInt(card, "CurrentUpgradeLevel", 0)));
            }

            ReplayRecorder.Line("pick")
                ?.Set("decision_id", joined ? _selectDecision : (int?)null)
                .Set("decision_type", joined ? _selectDecisionType : null)
                .Set("n_picked", picked.Count)
                .Set("selector", SelectorName(__0))
                .Who(__0, legacy: true)
                .Set("cards", picked)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static string? SelectorName(object? player)
    {
        object? selector;
        if (_selectorProp != null) selector = Reflect.Read(_selectorProp);
        else if (_getSelector != null && _selectorStackProp != null && player != null)
        {
            try
            {
                var stack = _selectorStackProp.GetValue(Reflect.Read(_runManagerProp));
                if (stack == null) return null;
                selector = _getSelector.Invoke(stack, new[] { player });
            }
            catch { return null; }
        }
        else return null;
        return selector == null ? "human" : selector.GetType().Name;
    }

    private static bool? Mine(object? player)
        => LocalPlayer.IsCoop ? LocalPlayer.IsLocalPlayer(player) : (bool?)null;

    // RunState.Players, reached from the player itself so a stale LiveRunState can't misplace it.
    private static IEnumerable? PlayersOf(object? player)
        => Reflect.GetMember(Reflect.GetMember(player, "RunState"), "Players") as IEnumerable
           ?? Reflect.GetMember(Core.Sts2Access.LiveRunState, "Players") as IEnumerable;

    internal static int? PlayerSlot(object? player)
        => player == null ? null : CoopRows.SlotIn(PlayersOf(player), player);

    // Co-op only: `mine` and `player_slot` for the row's player (see CoopRows). `legacy` keeps a
    // row that wrote `mine` before v10 writing mine:false when its player can't be read, as
    // Mine(null) always did; a row new in v10 writes nothing then.
    private static ReplayLine Who(this ReplayLine line, object? player, bool legacy = false)
    {
        if (!LocalPlayer.IsCoop) return line;
        if (player == null) return legacy ? line.Set("mine", false) : line;
        return CoopRows.Owner(line, true, LocalPlayer.IsLocalPlayer(player), PlayerSlot(player));
    }

    // Co-op only: <prefix>_mine / <prefix>_player_slot when `creature` is a player,
    // <prefix>_owner_mine / <prefix>_owner_slot when it is a player's pet.
    private static ReplayLine WhoCreature(this ReplayLine line, string prefix, object? creature)
    {
        if (!LocalPlayer.IsCoop || creature == null) return line;
        if (Reflect.GetMember(creature, "Player") is { } player)
            return CoopRows.Side(line, prefix, true, LocalPlayer.IsLocalPlayer(player), PlayerSlot(player),
                                 null, null);
        if (Reflect.GetMember(creature, "PetOwner") is { } owner)
            return CoopRows.Side(line, prefix, true, null, null,
                                 LocalPlayer.IsLocalPlayer(owner), PlayerSlot(owner));
        return line;
    }

    private static object? CardOwner(object? card) => Reflect.GetMember(card, "Owner");

    // v10, co-op: a row whose player is known links only to a decision of that same player, or
    // to a shared one. Before v10 a teammate's relic, upgrade or acquire could take the local
    // player's open decision_id when both happened together. Single-player: always true.
    private static bool OwnsDecision(object? decisionOwner, object? rowPlayer)
        => CoopRows.OwnsDecision(LocalPlayer.IsCoop, decisionOwner, rowPlayer);

    // The open decision id for a row of `rowPlayer`, or 0 when that decision is someone else's.
    private static int Dec(object? rowPlayer)
        => OwnsDecision(_decisionOwner, rowPlayer) ? _decision : 0;

    private static void CardRemoved(object __1)
    {
        try
        {
            ReplayRecorder.Line("remove")
                ?.Set("decision_id", Dec(CardOwner(__1)) > 0 ? _decision : PeerEventDec(CardOwner(__1)))
                .Set("option_index", SelectIndexOf(__1))
                .Set("c", CardInstances.Of(__1))
                .Set("id", Ids.Bare(Reflect.GetString(__1, "Id")))
                .Who(CardOwner(__1))
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void ItemPurchased(object __1, object __2, int __3)
    {
        try
        {
            _pendingBuys.Remove(__2, out var pending);
            var kind = pending?.Kind ?? ShopKind(__2);

            var line = ReplayRecorder.Line("buy");
            if (line != null)
            {
                var selects = ShopRows.OpensCardSelect(kind, Reflect.GetString(__2, "MerchantEntryType"))
                              && (kind == "removal_service" || _decisionType?.StartsWith("deck_select") == true);
                line.Set("decision_id", selects && Dec(__1) > 0 ? _decision : (int?)null);
                EntryFields(line, __2, __1, kind, pending?.Id, pending?.StartSeq)
                    .Who(__1, legacy: true)
                    .Set("cost_current", __3)
                    .Set("cost_resource", "gold")
                    .Set("gold_on_hand", Reflect.GetInt(__1, "Gold", 0))
                    .Emit();
            }
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static int? ShopSlot(object player, object entry, string kind)
    {
        try
        {
            if (kind == "removal_service") return null;
            var room = Reflect.GetMember(Reflect.GetMember(player, "RunState"), "CurrentRoom");
            var inv = Core.RoomExport.MerchantInventory(room, player);
            if (inv == null) return null;

            var lists = kind switch
            {
                "card" => new[] { "CharacterCardEntries", "ColorlessCardEntries" },
                "relic" => new[] { "RelicEntries" },
                "potion" => new[] { "PotionEntries" },
                "blitz" => new[] { "BlitzEntries" },
                _ => Array.Empty<string>(),
            };
            var i = 0;
            foreach (var listName in lists)
            {
                foreach (var e in Enumerate(Reflect.GetMember(inv, listName)))
                {
                    if (ReferenceEquals(e, entry)) return i;
                    i++;
                }
            }
        }
        catch { }
        return null;
    }

    private static void RewardTaken(object __1, object __2)
    {
        try
        {
            var kind = __2.GetType().Name;
            var line = ReplayRecorder.Line("resolve");
            if (line == null) return;
            line.Set("decision_id", kind == "RelicReward" ? RelicRewardDecision(__2, mint: false)
                                    : Dec(__1) > 0 ? _decision : (int?)null)
                .Set("reward_kind", kind);
            switch (kind)
            {
                case "PotionReward":
                    line.Set("id", Ids.Bare(Reflect.GetString(Reflect.GetMember(__2, "Potion"), "Id")));
                    break;
                case "GoldReward":
                    line.Set("gold", Reflect.GetInt(__2, "Amount", 0));
                    break;
                case "RelicReward":
                    line.Set("id", Ids.Bare(Reflect.GetString(Reflect.GetMember(__2, "Relic"), "Id")));
                    break;
            }
            line.Who(__1).Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void CardChangedPiles(object __0, object __1, object __2, object __3)
    {
        try
        {
            if (__1 != null) return;
            if (__3?.ToString() != "None") return;
            var room = Reflect.GetMember(__0, "CurrentRoom");
            if (room == null) return;

            var acquiredId = Ids.Bare(Reflect.GetString(__2, "Id"));
            var cardOwner = CardOwner(__2);
            int? optionIndex = null;
            var decisionForCard = 0;
            if (acquiredId != null && _ambiguousOffers?.Contains(acquiredId) != true)
            {
                if (_offerIndex != null && OwnsDecision(_decisionOwner, cardOwner)
                    && _offerIndex.TryGetValue(acquiredId, out var oi))
                { optionIndex = oi; decisionForCard = _decision; }
                else if (_prevOfferIndex != null && OwnsDecision(_prevDecisionOwner, cardOwner)
                         && _prevOfferIndex.TryGetValue(acquiredId, out var po))
                { optionIndex = po; decisionForCard = _prevDecision; }
            }
            var offered = optionIndex != null;
            var roomName = room.GetType().Name;
            var source = offered ? "reward"
                : roomName == "MerchantRoom" ? "shop"
                : roomName == "EventRoom" ? "event"
                : "granted";

            ReplayRecorder.Line("acquire")
                ?.Set("decision_id", offered ? decisionForCard
                        : source == "granted" || source == "shop" ? (int?)null
                        : _decisionType == "deck_select_remove"
                          || _decisionType == EnchantSelectType ? (int?)null
                        : Dec(cardOwner) > 0 ? _decision
                        : source == "event" ? PeerEventDec(cardOwner) : null)
                .Set("source", source)
                .Set("c", CardInstances.Of(__2))
                .Set("id", acquiredId)
                .Set("option_index", optionIndex)
                .Who(CardOwner(__2))
                .Emit();
            // A card reward the card resolved is not matched again: left in the previous slot,
            // its offers would claim a later card of the same id (a shop buy floors later read as
            // source "reward" with that decision). The decision before it keeps its place, so in
            // co-op the other player's open card reward can still be matched.
            if (offered && decisionForCard == _decision)
            {
                var (pd, po, pi) = (_prevDecision, _prevDecisionOwner, _prevOfferIndex);
                DemoteDecision();
                (_prevDecision, _prevDecisionOwner, _prevOfferIndex) = (pd, po, pi);
            }
            else if (offered)
            {
                _prevDecision = 0;
                _prevDecisionOwner = null;
                _prevOfferIndex = null;
            }
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void UpgradesStarting(object __0, out List<(object Card, int Level)>? __state)
    {
        __state = null;
        try
        {
            __state = Enumerate(__0).Select(c => (c, Reflect.GetInt(c, "CurrentUpgradeLevel", 0))).ToList();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void UpgradesDone(List<(object Card, int Level)>? __state)
    {
        if (__state == null) return;
        foreach (var (card, before) in __state)
        {
            try
            {
                if (Reflect.GetInt(card, "CurrentUpgradeLevel", 0) > before) CardUpgraded(card);
            }
            catch { }
        }
    }

    private static void CardUpgraded(object __0)
    {
        try
        {
            if (!LiveCards.Record(__0)) return;
            ReplayRecorder.MarkDeckChanged();
            var offered = _decisionType == UpgradeSelectType;
            ReplayRecorder.Line("upgrade")
                ?.Set("decision_id", Dec(CardOwner(__0)) > 0 && (offered || _decisionType is "event" or "rest")
                    ? _decision : PeerEventDec(CardOwner(__0)))
                .Set("option_index", offered ? SelectIndexOf(__0) : null)
                .Set("c", CardInstances.Of(__0))
                .Set("id", Ids.Bare(Reflect.GetString(__0, "Id")))
                .Who(CardOwner(__0))
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static int _levelBeforeDowngrade;

    private static void DowngradeStarting(object __0)
    {
        try { _levelBeforeDowngrade = Reflect.GetInt(__0, "CurrentUpgradeLevel", 0); } catch { }
    }

    private static void CardDowngraded(object __0)
    {
        try
        {
            var before = _levelBeforeDowngrade;
            _levelBeforeDowngrade = 0;
            var after = Reflect.GetInt(__0, "CurrentUpgradeLevel", 0);
            if (after >= before) return;
            if (!LiveCards.Record(__0)) return;
            ReplayRecorder.MarkDeckChanged();
            ReplayRecorder.Line("downgrade")
                ?.Set("decision_id", _decisionType == "event" && Dec(CardOwner(__0)) > 0 ? _decision
                    : PeerEventDec(CardOwner(__0)))
                .Set("c", CardInstances.Of(__0))
                .Set("id", Ids.Bare(Reflect.GetString(__0, "Id")))
                .Set("from_up", before)
                .Set("up", after)
                .Who(CardOwner(__0))
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void CardEnchanted(object __0, object __1, decimal __2, object? __result)
    {
        try
        {
            if (__result == null) return;
            if (!LiveCards.Record(__1)) return;

            var offered = _decisionType == EnchantSelectType;
            var optionIndex = offered ? SelectIndexOf(__1) : null;

            ReplayRecorder.MarkDeckChanged();
            ReplayRecorder.Line("enchant")
                ?.Set("decision_id", optionIndex != null ? _decision : (int?)null)
                .Set("option_index", optionIndex)
                .Set("c", CardInstances.Of(__1))
                .Set("id", Ids.Bare(Reflect.GetString(__1, "Id")))
                .Set("enchantment", Ids.Bare(Reflect.GetString(__0, "Id")))
                .Set("amount", __2)
                .Set("amount_total", Reflect.GetInt(__result, "Amount", 0))
                .Set("pile", PileName(__1))
                .Who(CardOwner(__1))
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static string PileName(object? card)
    {
        var pile = Reflect.GetMember(card, "Pile");
        var type = pile == null ? "None" : Reflect.GetString(pile, "Type");
        return (type ?? "unknown").ToLowerInvariant();
    }

    // Card rows (transform, upgrade, downgrade, enchant, afflict) are written only for cards of
    // the live run; see LiveCards. DebugOnlyGetState is public on both RunManager and
    // CombatManager in the pre-v0.113 decompile and in v0.113 (RunManager.cs:1686, CombatManager.cs:179).
    private static void BindLiveCards(Type? runManager)
    {
        var runInstance = Reflect.StaticProperty(runManager, "Instance");
        var combatInstance = Reflect.StaticProperty(_combatManagerType, "Instance");
        var runGet = runManager?.GetMethod("DebugOnlyGetState", Type.EmptyTypes);
        var combatGet = _combatManagerType?.GetMethod("DebugOnlyGetState", Type.EmptyTypes);
        if (runInstance == null || combatInstance == null || runGet == null || combatGet == null)
            MainFile.Logger.Info("replay-hooks: RunManager/CombatManager.DebugOnlyGetState not found; "
                                 + "transform rows are omitted (no card can be proven live)");
        LiveCards.Bind(
            runInstance == null || runGet == null ? null
                : () => Reflect.Read(runInstance) is { } rm ? runGet.Invoke(rm, null) : null,
            combatInstance == null || combatGet == null ? null
                : () => Reflect.Read(combatInstance) is { } cm ? combatGet.Invoke(cm, null) : null);
    }

    // Thread-static: a simulating mod can run CardCmd.Transform on clones off the main
    // thread, and a shared slot let its originals overwrite the live one (rows with no from_c).
    [ThreadStatic] private static object? _transformFrom;

    private static void TransformedFrom(object __instance)
    {
        _transformFrom = __instance;
    }

    private static void TransformedTo(object __instance)
    {
        var from = _transformFrom;
        _transformFrom = null;
        EmitTransform(from, __instance);
    }

    private static void TransformedInto(object __instance, object __0) => EmitTransform(__instance, __0);

    private static void EmitTransform(object? from, object __instance)
    {
        try
        {
            if (!LiveCards.RecordTransform(__instance)) return;
            var offered = _decisionType == TransformSelectType;
            ReplayRecorder.Line("transform")
                ?.Set("decision_id", Dec(CardOwner(__instance)) > 0 && (offered || _decisionType is "event" or "rest")
                    ? _decision : PeerEventDec(CardOwner(__instance)))
                .Set("option_index", offered ? SelectIndexOf(from) : null)
                .Set("from_c", from == null ? (int?)null : CardInstances.Of(from))
                .Set("from_id", Ids.Bare(Reflect.GetString(from, "Id")))
                .Set("to_c", CardInstances.Of(__instance))
                .Set("to_id", Ids.Bare(Reflect.GetString(__instance, "Id")))
                .Who(CardOwner(__instance))
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void RelicObtained(object __0, object __1)
    {
        try
        {
            var fromShelf = _pendingBuys.Count > 0;
            var grantable = _decisionType is "event" or "rest"
                || _decisionType == TreasureType && _treasureOfferIds?.Contains(Ids.Bare(Reflect.GetString(__0, "Id")) ?? "") == true;
            ReplayRecorder.Line("relic")
                ?.Set("decision_id",
                      fromShelf ? null : grantable && Dec(__1) > 0 ? _decision : PeerEventDec(__1))
                .Set("id", Ids.Bare(Reflect.GetString(__0, "Id")))
                .Who(__1)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static bool _replacingRelic;

    private static void RelicReplacing() => _replacingRelic = true;

    private static void RelicRemoved(object __0)
    {
        try
        {
            var replacing = _replacingRelic;
            _replacingRelic = false;
            if (Reflect.GetMember(__0, "HasBeenRemovedFromState") is not true) return;
            ReplayRecorder.Line("relic_lost")
                ?.Set("decision_id",
                      replacing ? null
                      : _decisionType == "event" && Dec(Reflect.GetMember(__0, "Owner")) > 0 ? _decision
                      : PeerEventDec(Reflect.GetMember(__0, "Owner")))
                .Set("id", Ids.Bare(Reflect.GetString(__0, "Id")))
                .Set("reason", replacing ? "replaced" : "removed")
                .Who(Reflect.GetMember(__0, "Owner"), legacy: true)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void PotionUsed(object __2, object __3) => Potion("potion_used", __2, __3);
    private static void PotionStarting(object __2, object __3) => Potion("potion_start", __2, __3);

    private static void ConsoleCommand(object? __0, string __1, string[] __2)
    {
        try
        {
            ReplayRecorder.Line("console")
                ?.Set("cmd", __1)
                .Set("args", __2 is { Length: > 0 } ? __2.ToList() : null)
                .Who(__0, legacy: true)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }
    private static void PotionProcured(object __2) => Potion("potion_got", __2);
    private static void PotionDiscarded(object __2) => Potion("potion_dropped", __2);

    private static void Potion(string kind, object potion, object? target = null)
    {
        try
        {
            ReplayRecorder.Line(kind)
                ?.Set("id", Ids.Bare(Reflect.GetString(potion, "Id")))
                .Set("target",
                     target == null ? null : Ids.Bare(Reflect.GetString(target, "ModelId")))
                .Set("target_cid", CreatureSlots.Maybe(target))
                .Who(Reflect.GetMember(potion, "Owner"))
                .WhoCreature("target", target)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void RestHeal(object __1, bool __2)
    {
        try
        {
            if (_restFunnel && !__2) return;
            ReplayRecorder.Line("rest")
                ?.Set("option", "heal")
                .SetFlag("mimicked", __2)
                .Who(__1)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void RestSmith(object __1)
    {
        if (_restFunnel) return;
        try { ReplayRecorder.Line("rest")?.Set("option", "smith").Who(__1).Emit(); } catch { }
    }

    private static bool _restFunnel;

    private static int _restDecision;
    private static int _restChoiceIndex;

    private static MethodInfo? _restOptionsFor;

    private sealed record RestChoice(object Player, string? Id, int Index, bool Mine, int Decision);
    private static RestChoice? _restPending;

    private static void RestSiteEntered(object __1)
    {
        try
        {
            if (__1?.GetType().Name != "RestSiteRoom") return;
            _restChoiceIndex = 0;
            OfferRest(Reflect.GetMember(__1, "Options"));
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void OfferRest(object? list)
    {
        _restDecision = 0;
        var options = new List<ReplayLine>();
        var selectable = 0;
        var enabledKnown = true;
        foreach (var opt in Enumerate(list))
        {
            var row = new ReplayLine("o")
                .Set("option_index", options.Count)
                .Set("option_kind", "rest_option")
                .Set("option_id", Reflect.GetString(opt, "OptionId")?.ToLowerInvariant())
                .SetFlag("presented", true);
            if (Reflect.GetMember(opt, "IsEnabled") is bool enabled)
            {
                row.SetFlag("selectable", enabled);
                if (enabled) selectable++;
                else row.Set("selectable_reason", "disabled");
            }
            else enabledKnown = false;
            options.Add(row);
        }
        if (options.Count == 0) return;
        if (ReplayRecorder.Line("decision") is not { } line) return;
        _restDecision = ReplayRecorder.NextDecisionId();
        line.Set("decision_id", _restDecision)
            .Set("decision_type", "rest")
            .Set("source", "rest_site")
            .Set("choice_index", _restChoiceIndex)
            .SetFlag("decline_available", _restChoiceIndex > 0)
            .Set("n_presented", options.Count)
            .Set("n_selectable", enabledKnown ? selectable : (int?)null)
            .Set("options", options)
            .Who(Core.Sts2Access.LivePlayer)
            .Emit();
    }

    private static void RestChoosing(object __instance, object __0, int __1)
    {
        _restPending = null;
        try
        {
            object? opt = null;
            try { opt = ElementAt(_restOptionsFor?.Invoke(__instance, new[] { __0 }), __1); }
            catch { }
            var mine = !LocalPlayer.IsCoop || LocalPlayer.IsLocalPlayer(__0);
            var decision = mine ? _restDecision : 0;
            if (decision > 0)
            {
                DemoteDecision();
                _decision = decision;
                _decisionOwner = __0;
                _decisionType = "rest";
            }
            _restPending = new RestChoice(__0, Reflect.GetString(opt, "OptionId")?.ToLowerInvariant(),
                                          __1, mine, decision);
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void RestChosen(object? __result)
    {
        var choice = _restPending;
        _restPending = null;
        try
        {
            if (choice == null || __result is not System.Threading.Tasks.Task<bool> task) return;
            task.ContinueWith(t => RestChoiceSettled(choice, t),
                System.Threading.CancellationToken.None,
                System.Threading.Tasks.TaskContinuationOptions.ExecuteSynchronously,
                System.Threading.Tasks.TaskScheduler.Default);
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void RestChoiceSettled(RestChoice choice, System.Threading.Tasks.Task<bool> t)
    {
        try
        {
            if (choice.Decision > 0 && _decisionType == "rest" && _decision == choice.Decision)
                DemoteDecision();
            if (t.Status != System.Threading.Tasks.TaskStatus.RanToCompletion || !t.Result) return;

            var line = ReplayRecorder.Line("rest");
            line?.Set("option", choice.Id)
                .Set("decision_id", choice.Decision > 0 ? choice.Decision : (int?)null)
                .Set("option_index", choice.Decision > 0 ? choice.Index : (int?)null)
                .Who(choice.Player, legacy: true);
            if (choice.Id == "heal") line?.SetFlag("mimicked", false);
            line?.Emit();

            if (!choice.Mine) return;
            _restChoiceIndex++;
            OfferRest(Reflect.Call(Reflect.GetStatic(
                HookPatcher.FindType("MegaCrit.Sts2.Core.Runs.RunManager"), "Instance") is { } rm
                    ? Reflect.GetMember(rm, "RestSiteSynchronizer") : null, "GetLocalOptions"));
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static readonly ConditionalWeakTable<object, StrongBox<int>> _relicCounters = new();

    private static void RelicCounterChanged(object __instance)
    {
        try
        {
            if (Reflect.GetMember(Reflect.GetStatic(_combatManagerType, "Instance"),
                                  "IsInProgress") is not false) return;
            if (Reflect.GetMember(__instance, "DisplayAmount") is not int n) return;
            var owner = Reflect.GetMember(__instance, "Owner");
            if (owner == null) return;
            if (_relicCounters.TryGetValue(__instance, out var last) && last.Value == n) return;
            if (ReplayRecorder.Line("relic_counter") is not { } line) return;
            _relicCounters.AddOrUpdate(__instance, new StrongBox<int>(n));
            line.Set("id", Ids.Bare(Reflect.GetString(__instance, "Id")))
                .Set("n", n)
                .Set("decision_id", _decisionType is "event" or "rest" && Dec(owner) > 0
                                        ? _decision : PeerEventDec(owner))
                .Who(owner, legacy: true)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static string? _pendingDeckKind;

    private static void RemovalSelectEntering() => _pendingDeckKind = "remove";
    private static void RemovalSelectLeft() => _pendingDeckKind = null;

    private static string? PromptKey(object? prefs)
        => Reflect.GetString(Reflect.GetMember(prefs, "Prompt"), "LocEntryKey");

    private static void UpgradeSelectOffered(object __0, object __1)
    {
        try
        {
            var cards = DeckCards(__0).Where(c => Reflect.GetMember(c, "IsUpgradable") is true).ToList();
            if (cards.Count == 0) return;
            OpenSelectOffer("deck_select", "upgrade", __0, __1, cards, filter: null)?.Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void TransformSelectOffered(object __0, object __1)
    {
        try
        {
            var cards = DeckCards(__0).Where(c =>
                Reflect.GetMember(c, "IsTransformable") is true
                && Reflect.GetMember(c, "Type") is { } t && t.ToString() != "Quest").ToList();
            if (cards.Count == 0) return;
            OpenSelectOffer("deck_select", "transform", __0, __1, cards, filter: null)?.Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static IEnumerable<object> DeckCards(object? player)
        => Enumerate(Reflect.GetMember(Reflect.GetMember(player, "Deck"), "Cards"));

    private const string TreasureType = "treasure";
    private static HashSet<string>? _treasureOfferIds;

    private static void TreasureOffered(object __instance)
    {
        try
        {
            var relics = Enumerate(Reflect.GetMember(__instance, "CurrentRelics")).ToList();
            if (relics.Count == 0) return;
            if (ReplayRecorder.Line("decision") is not { } line) return;
            DemoteDecision();
            _decision = ReplayRecorder.NextDecisionId();
            _decisionType = TreasureType;
            _treasureOfferIds = new HashSet<string>();

            var options = new List<ReplayLine>();
            for (var i = 0; i < relics.Count; i++)
            {
                var id = Ids.Bare(Reflect.GetString(relics[i], "Id"));
                if (id != null) _treasureOfferIds.Add(id);
                options.Add(new ReplayLine("o")
                    .Set("option_index", i)
                    .Set("option_kind", "relic")
                    .Set("option_id", id)
                    .SetFlag("presented", true)
                    .SetFlag("selectable", true));
            }
            line.Set("decision_id", _decision)
                .Set("decision_type", TreasureType)
                .Set("source", "treasure")
                .Set("n_presented", options.Count)
                .Set("n_selectable", options.Count)
                .SetFlag("decline_available", true)
                .Set("options", options)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void TreasurePicked(object __instance, object __0, int? __1)
    {
        try
        {
            if (_decisionType != TreasureType) return;
            var relics = Enumerate(Reflect.GetMember(__instance, "CurrentRelics")).ToList();
            if (relics.Count == 0 || __1 >= relics.Count || __1 < 0) return;
            ReplayRecorder.Line("outcome")
                ?.Set("decision_id", _decision)
                .Set("decision_type", TreasureType)
                .Set("outcome", __1 == null ? "skip" : "select")
                .Set("option_id", __1 is int i ? Ids.Bare(Reflect.GetString(relics[i], "Id")) : null)
                .Set("selected_option_indices", __1 is int j ? new List<int> { j } : new List<int>())
                .Who(__0, legacy: true)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void TreasureEmpty()
    {
        try
        {
            if (ReplayRecorder.Line("decision") is not { } line) return;
            line.Set("decision_id", ReplayRecorder.NextDecisionId())
                .Set("decision_type", TreasureType)
                .Set("source", "treasure")
                .Set("n_presented", 0)
                .Set("n_selectable", 0)
                .SetFlag("decline_available", false)
                .Set("options", new List<ReplayLine>())
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static readonly ConditionalWeakTable<object, StrongBox<int>> _relicRewardDecisions = new();

    private static int? RelicRewardDecision(object reward, bool mint)
    {
        if (_relicRewardDecisions.TryGetValue(reward, out var box)) return box.Value;
        if (!mint) return null;
        var id = Ids.Bare(Reflect.GetString(Reflect.GetMember(reward, "Relic"), "Id"));
        if (id == null) return null;
        if (ReplayRecorder.Line("decision") is not { } line) return null;
        var decision = ReplayRecorder.NextDecisionId();
        _relicRewardDecisions.AddOrUpdate(reward, new StrongBox<int>(decision));
        line.Set("decision_id", decision)
            .Set("decision_type", "relic_reward")
            .Set("source", "reward")
            .Set("n_presented", 1)
            .Set("n_selectable", 1)
            .SetFlag("decline_available", true)
            .Set("options", new List<ReplayLine>
            {
                new ReplayLine("o")
                    .Set("option_index", 0)
                    .Set("option_kind", "relic")
                    .Set("option_id", id)
                    .SetFlag("presented", true)
                    .SetFlag("selectable", true),
            })
            .Who(Reflect.GetMember(reward, "Player"))
            .Emit();
        return decision;
    }

    private static void RelicRewardSelecting(object __instance)
    {
        try { RelicRewardDecision(__instance, mint: true); }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void RelicRewardSkipped(object __instance)
    {
        try
        {
            if (Reflect.GetMember(__instance, "_wasTaken") is not false) return;
            if (RelicRewardDecision(__instance, mint: true) is not { } decision) return;
            ReplayRecorder.Line("outcome")
                ?.Set("decision_id", decision)
                .Set("decision_type", "relic_reward")
                .Set("outcome", "skip")
                .Who(Reflect.GetMember(__instance, "Player"))
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static int _eventDecision;

    private static int _eventPageIndex = -1;

    private static string? _eventId;

    private static PropertyInfo? _optLockedProp;
    private static PropertyInfo? _optProceedProp;
    private static MethodInfo? _addVarsMethod;

    // A teammate's event in co-op. Every player has their own EventModel (EventSynchronizer
    // .BeginEvent makes one per player) and this client runs the teammate's too, so their pages
    // and choices arrive here. They are written with the teammate's mine/player_slot but kept
    // out of the local decision state (_decision, _event*), which other rows link to.
    private sealed class PeerEvent
    {
        public int Page = -1;
        public int Decision;
    }

    private static readonly ConditionalWeakTable<object, PeerEvent> PeerEvents = new();

    // v10: the event decision a teammate last chose, kept until they leave the room, so the
    // card, relic or upgrade that choice grants them links to it as the local player's do.
    private static readonly Dictionary<object, int> _peerEventChoice = new(ReferenceEqualityComparer.Instance);

    // The teammate's chosen event decision for a row of `player`, or null (the local player, no
    // choice, or single-player). Rows use it only when no decision of their own matched.
    private static int? PeerEventDec(object? player)
        => player != null && IsPeer(player) && _peerEventChoice.TryGetValue(player, out var d) ? d : null;

    private static bool IsPeer(object? player)
        => LocalPlayer.IsCoop && player != null && !LocalPlayer.IsLocalPlayer(player);

    private static void EventBegun(object __0)
    {
        try
        {
            if (IsPeer(__0))
            {
                PeerEvents.AddOrUpdate(__0, new PeerEvent());
                _peerEventChoice.Remove(__0);
                return;
            }
            _eventPageIndex = -1;
            _eventDecision = 0;
            _eventId = null;
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void EventPageShown(object __instance)
    {
        try
        {
            var owner = Reflect.GetMember(__instance, "Owner");
            if (LocalPlayer.IsCoop && owner == null) return;
            var peer = IsPeer(owner) ? PeerEvents.GetValue(owner!, _ => new PeerEvent()) : null;

            int pageIndex;
            if (peer != null)
            {
                peer.Decision = 0;
                pageIndex = ++peer.Page;
            }
            else
            {
                _eventDecision = 0;
                pageIndex = ++_eventPageIndex;
                _eventId = Ids.Bare(Reflect.GetString(__instance, "Id"));
            }

            var options = new List<ReplayLine>();
            var index = 0;
            var real = 0;
            var selectable = 0;
            var lockedKnown = true;
            string? pageKey = null;
            var pageKeyAgrees = true;

            foreach (var opt in Enumerate(Reflect.GetMember(__instance, "CurrentOptions")))
            {
                var key = Reflect.GetString(opt, "TextKey");
                var proceed = OptFlag(_optProceedProp, opt);
                var locked = OptFlag(_optLockedProp, opt);
                if (proceed is not true) real++;
                if (locked == null) lockedKnown = false;
                else if (locked == false) selectable++;

                var row = new ReplayLine("o")
                    .Set("option_index", index++)
                    .Set("option_kind", proceed is true ? "proceed" : "event_option")
                    .Set("option_id", key)
                    .Set("label", OptionText(__instance, opt, "Title"))
                    .Set("desc", OptionText(__instance, opt, "Description"))
                    .Set("grants_card", RoomExport.OptionCard(opt))
                    .Set("grants_relic", Ids.Bare(Reflect.GetString(Reflect.GetMember(opt, "Relic"), "Id")))
                    .SetFlag("presented", true);
                if (locked != null)
                {
                    row.SetFlag("selectable", locked == false);
                    if (locked == true) row.Set("selectable_reason", "locked");
                }
                options.Add(row);

                if (PageKeyOf(key) is not { } p) continue;
                if (pageKey == null) pageKey = p;
                else if (pageKey != p) pageKeyAgrees = false;
            }

            if (real == 0) return;

            if (ReplayRecorder.Line("decision") is not { } line) return;
            var decision = ReplayRecorder.NextDecisionId();
            if (peer != null) peer.Decision = decision;
            else _eventDecision = decision;
            line.Set("decision_id", decision)
                .Set("decision_type", "event")
                .Set("source", "event")
                .Set("event_id", peer != null ? Ids.Bare(Reflect.GetString(__instance, "Id")) : _eventId)
                .Set("page_index", pageIndex)
                .Set("page_key", pageKeyAgrees ? pageKey : null)
                .Set("n_presented", options.Count)
                .Set("n_selectable", lockedKnown ? selectable : (int?)null)
                .Set("options", options)
                .Who(owner);
            StampEventFloor(line, owner);
            line.Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void EventOptionChosen(object __instance, object __0, int __1)
    {
        try
        {
            var model = Reflect.CallWith(__instance, "GetEventForPlayer", __0);
            var opt = ElementAt(Reflect.GetMember(model, "CurrentOptions"), __1);
            var chosenKey = Reflect.GetString(opt, "TextKey");
            var label = OptionText(model, opt, "Title") ?? chosenKey;

            if (IsPeer(__0))
            {
                var peerDecision = PeerEvents.TryGetValue(__0, out var peer) ? peer.Decision : 0;
                ReplayRecorder.Line("outcome")
                    ?.Set("decision_id", peerDecision > 0 ? peerDecision : (int?)null)
                    .Set("decision_type", "event")
                    .Set("outcome", "chosen")
                    .Set("option_index", __1)
                    .Set("option_id", chosenKey)
                    .Set("label", label)
                    .Who(__0)
                    .Emit();
                if (peerDecision > 0) _peerEventChoice[__0] = peerDecision;
                return;
            }

            DemoteDecision();
            if (_eventDecision > 0)
            {
                _decision = _eventDecision;
                _decisionOwner = __0;
                _decisionType = "event";
            }

            ReplayRecorder.Line("outcome")
                ?.Set("decision_id", _eventDecision > 0 ? _eventDecision : (int?)null)
                .Set("decision_type", "event")
                .Set("outcome", "chosen")
                .Set("option_index", __1)
                .Set("option_id", chosenKey)
                .Set("label", label)
                .Who(__0)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void EventProceedClicked(object __0)
    {
        try
        {
            if (OptFlag(_optLockedProp, __0) is true) return;
            if (OptFlag(_optProceedProp, __0) is not true) return;
            _eventDecision = 0;
            ReplayRecorder.Line("event_proceed")
                ?.Set("event_id", _eventId)
                .Set("page_index", _eventPageIndex >= 0 ? _eventPageIndex : (int?)null)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    // Crystal Sphere (CrystalSphereMinigame, v0.113). Every dig goes through CellClicked,
    // which the screen calls only for the local owner; rewards are paid from the items
    // OnItemRevealed appends, in that order. A member that cannot be read throws into Fault,
    // so a missing dig shows up as a hook_error rather than a row with a guessed value.
    // v10: rows are no longer dropped for a teammate's minigame and carry mine/player_slot. The
    // teammate's digs run on their own machine, so in practice their sphere arrives here only
    // as the CrystalSphereRewardsMessage peer_msg row.
    private static void SphereDug(object __instance, object __0)
    {
        try
        {
            var owner = Reflect.GetMember(__instance, "Owner");
            if (LocalPlayer.IsCoop && owner == null) return;
            if (ReplayRecorder.Line("sphere_dig") is not { } line) return;
            StampEventFloor(line, owner);
            SphereRows.Dig(line,
                    SphereInt(__0, "X"), SphereInt(__0, "Y"),
                    Reflect.GetString(__instance, "CrystalSphereTool")
                        ?? throw new InvalidOperationException("CrystalSphereTool unreadable"),
                    SphereInt(__instance, "DivinationCount"))
                .Who(owner)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void SphereRevealed(object __instance, object __0)
    {
        try
        {
            var owner = Reflect.GetMember(__instance, "Owner");
            if (LocalPlayer.IsCoop && owner == null) return;
            if (ReplayRecorder.Line("sphere_reveal") is not { } line) return;
            StampEventFloor(line, owner);
            var ser = Reflect.Call(__0, "ToSerializable")
                      ?? throw new InvalidOperationException("ToSerializable unreadable");
            var pos = Reflect.GetMember(__0, "Position");
            SphereRows.Reveal(line,
                    Reflect.GetString(ser, "type") ?? throw new InvalidOperationException("item type unreadable"),
                    SphereInt(pos, "X"), SphereInt(pos, "Y"),
                    Reflect.GetString(ser, "cardRarity"),
                    Reflect.GetString(ser, "potionRarity"),
                    Reflect.GetMember(ser, "isBigGold") as bool?)
                .Who(owner)
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void SphereEnding(object __instance)
    {
        try
        {
            var owner = Reflect.GetMember(__instance, "Owner");
            if (LocalPlayer.IsCoop && owner == null) return;
            if (Reflect.GetMember(Reflect.GetMember(__instance, "_completionSource"), "Task")
                    is not System.Threading.Tasks.Task done)
                throw new InvalidOperationException("_completionSource unreadable");
            if (done.IsCompleted) return;
            if (ReplayRecorder.Line("sphere_end") is not { } line) return;
            StampEventFloor(line, owner);
            SphereRows.Forced(line, SphereInt(__instance, "DivinationCount")).Who(owner).Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    // RunLocationTargetedMessageBuffer.CallHandlersOfType(Type, INetMessage, ulong senderId), a
    // prefix: the row lands before the rows the handler causes (a teammate's buy, relic, gold).
    // It runs only for messages from other peers; the local player's own choices never come
    // back through it. Written in co-op only. The sender is written as a player slot, never as
    // its net id.
    private static void PeerMessageArrived(object __1, ulong __2)
    {
        try
        {
            if (!LocalPlayer.IsCoop || __1 == null) return;
            var type = __1.GetType().Name;
            if (!CoopRows.Records(type)) return;
            if (ReplayRecorder.Line("peer_msg") is not { } line) return;
            var players = Reflect.GetMember(Core.Sts2Access.LiveRunState, "Players") as IEnumerable;
            var local = LocalPlayer.NetId;
            CoopRows.PeerMessage(line, type, CoopRows.SlotOfNetId(players, __2),
                    local is { } me ? me == __2 : (bool?)null, __1)
                ?.Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static int SphereInt(object? target, string name)
        => Reflect.GetMember(target, name) is int v
            ? v
            : throw new InvalidOperationException($"{name} unreadable");

    private static bool? OptFlag(PropertyInfo? prop, object? opt)
    {
        if (prop == null || opt == null) return null;
        try { return prop.GetValue(opt) as bool?; }
        catch { return null; }
    }

    private static string? OptionText(object? model, object? opt, string member)
    {
        if (_addVarsMethod == null) return null;
        var loc = Reflect.GetMember(opt, member);
        if (loc == null) return null;
        var vars = Reflect.GetMember(model, "DynamicVars");
        if (vars == null) return null;
        try { _addVarsMethod.Invoke(vars, new[] { loc }); }
        catch { return null; }
        var text = Reflect.CallString(loc, "GetFormattedText");
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static string? PageKeyOf(string? textKey)
    {
        if (textKey == null) return null;
        const string pages = ".pages.";
        const string opts = ".options.";
        var start = textKey.IndexOf(pages, StringComparison.Ordinal);
        if (start < 0) return null;
        start += pages.Length;
        var end = textKey.IndexOf(opts, start, StringComparison.Ordinal);
        return end > start ? textKey.Substring(start, end - start) : null;
    }

    private static void StampEventFloor(ReplayLine line, object? owner)
    {
        var runState = Reflect.GetMember(owner, "RunState");
        if (runState == null) return;
        var floor = Reflect.GetInt(runState, "TotalFloor", -1);
        var actIndex = Reflect.GetInt(runState, "CurrentActIndex", -1);
        if (floor < 0 || actIndex < 0) return;
        line.Set("floor", floor).Set("act", actIndex + 1);
    }

    // v10, co-op only: a player's pet (Creature.PetOwner) says whose it is, as owner_mine and
    // owner_slot, on combat_start enemies/allies and spawn rows.
    private static ReplayLine CreatureEntry(ReplayLine row, object c)
    {
        row.Set("cid", CreatureSlots.Maybe(c))
            .Set("id", Ids.Bare(Reflect.GetString(c, "ModelId")))
            .Set("slot", Reflect.GetString(c, "SlotName"))
            .Set("hp", HpOf(c, "CurrentHp"))
            .Set("max_hp", HpOf(c, "MaxHp"));
        if (LocalPlayer.IsCoop && Reflect.GetMember(c, "PetOwner") is { } owner)
            row.Set("owner_mine", LocalPlayer.IsLocalPlayer(owner)).Set("owner_slot", PlayerSlot(owner));
        return row;
    }

    private static void CreatureAdded(object __instance, object __0)
    {
        try
        {
            if (Reflect.GetMember(__instance, "IsInProgress") is not true) return;
            if (ReplayRecorder.Line("spawn") is not { } line) return;
            CreatureEntry(line, __0)
                .Set("side", Reflect.GetMember(__0, "Side")?.ToString() switch
                {
                    "Enemy" => "enemy",
                    "Player" => "ally",
                    _ => null,
                })
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void CreatureEscaped(object __0)
    {
        try
        {
            ReplayRecorder.Line("escape")
                ?.Set("tgt", CreatureRef(__0))
                .Set("tgt_cid", CreatureSlots.Maybe(__0))
                .Emit();
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static readonly HashSet<object> _doomed = new(ReferenceEqualityComparer.Instance);

    private static void DoomKillStarting(object __0)
    {
        try
        {
            foreach (var c in Enumerate(__0)) _doomed.Add(c);
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void DoomKillDone(object __1)
    {
        try
        {
            foreach (var c in Enumerate(__1)) _doomed.Remove(c);
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static WeakReference<object>? _intentsShownFor;

    private static readonly ConditionalWeakTable<object, string> LastIntent = new();

    private static readonly Dictionary<Type, MethodInfo?> SingleDamageMethods = new();

    private static bool IntentsShownFor(object? combat)
        => combat != null && _intentsShownFor != null
           && _intentsShownFor.TryGetTarget(out var shown) && ReferenceEquals(shown, combat);

    private static void IntentTurnStarting()
    {
        _intentsShownFor = null;
    }

    private static void IntentsShown(object __0)
    {
        try
        {
            if (__0 == null || IntentsShownFor(__0)) return;
            _intentsShownFor = new WeakReference<object>(__0);
            foreach (var enemy in Enumerate(Reflect.GetMember(__0, "Enemies")))
            {
                var move = Reflect.GetMember(Reflect.GetMember(enemy, "Monster"), "NextMove");
                if (move != null) EmitIntent(enemy, move, "turn_start");
            }
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void IntentsCommitted(object __0, object __1)
    {
        try
        {
            if (__1?.ToString() != "Player") return;
            foreach (var enemy in Enumerate(Reflect.GetMember(__0, "Enemies")))
            {
                var move = Reflect.GetMember(Reflect.GetMember(enemy, "Monster"), "NextMove");
                if (move == null) continue;
                var (dmg, hits) = AttackNumbers(move, enemy);
                var sig = IntentSig(Reflect.GetString(move, "StateId"), dmg, hits);
                if (LastIntent.TryGetValue(enemy, out var last) && last == sig) continue;
                EmitIntent(enemy, move, "turn_end");
            }
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void MoveSetImmediate(object __instance, object __0, object __1)
    {
        try
        {
            if (__0 == null || __1 is not bool force) return;
            var owner = Reflect.GetMember(__instance, "Creature");
            if (owner == null) return;
            if (Reflect.Call(Reflect.GetMember(owner, "CombatState"), "IsLiveCombat") is not true) return;
            var from = Reflect.GetMember(__instance, "NextMove");
            if (!force && Reflect.GetMember(from, "CanTransitionAway") is not true) return;
            if (ReferenceEquals(from, __0)) return;
            MoveOwners.Remove(__0);
            MoveOwners.Add(__0, owner);
            EmitIntent(owner, __0, "set", Reflect.GetString(from, "StateId"));
        }
        catch (Exception e) { ReplayRecorder.Fault(e); }
    }

    private static void EmitIntent(object owner, object move, string at, string? from = null)
    {
        var id = Reflect.GetString(move, "StateId");
        var (dmg, hits) = AttackNumbers(move, owner);
        LastIntent.AddOrUpdate(owner, IntentSig(id, dmg, hits));
        var intents = IntentTypes(move);
        ReplayRecorder.Line("intent")
            ?.Set("src", CreatureRef(owner))
            .Set("src_cid", CreatureSlots.Maybe(owner))
            .Set("id", id)
            .Set("at", at)
            .Set("from", from)
            .Set("intents", intents.Count > 0 ? intents : null)
            .Set("dmg", dmg)
            .Set("hits", hits)
            .Emit();
    }

    private static string IntentSig(string? id, int? dmg, int? hits) => $"{id}|{dmg}|{hits}";

    private static List<string> IntentTypes(object move)
        => Enumerate(Reflect.GetMember(move, "Intents"))
            .Select(i => Reflect.GetMember(i, "IntentType")?.ToString()?.ToLowerInvariant())
            .Where(x => x != null).Select(x => x!).ToList();

    private static (int? dmg, int? hits) AttackNumbers(object move, object owner)
    {
        object? attack = null;
        MethodInfo? method = null;
        var count = 0;
        foreach (var intent in Enumerate(Reflect.GetMember(move, "Intents")))
        {
            var m = SingleDamageMethod(intent.GetType());
            if (m == null) continue;
            attack = intent;
            method = m;
            count++;
        }
        if (count != 1 || attack == null || method == null) return (null, null);
        int? dmg = null;
        try
        {
            if (method.Invoke(attack, new object?[] { null, owner }) is int d) dmg = d;
        }
        catch { }
        var hits = Reflect.GetMember(attack, "Repeats") is int r ? r : (int?)null;
        return (dmg, hits);
    }

    private static MethodInfo? SingleDamageMethod(Type type)
    {
        if (SingleDamageMethods.TryGetValue(type, out var cached)) return cached;
        MethodInfo? found = null;
        try
        {
            found = type.GetMethods(BindingFlags.Public | BindingFlags.Instance)
                .FirstOrDefault(m => m.Name == "GetSingleDamage" && m.ReturnType == typeof(int)
                                     && m.GetParameters().Length == 2);
        }
        catch { }
        SingleDamageMethods[type] = found;
        return found;
    }

    private static string? Coord(object? coord)
    {
        var raw = coord?.ToString();
        if (raw == null) return null;
        var open = raw.IndexOf('(');
        var close = raw.IndexOf(')');
        if (open < 0 || close <= open) return raw;
        return raw.Substring(open + 1, close - open - 1).Replace(" ", "");
    }

    private static object? ElementAt(object? source, int index)
    {
        if (index < 0) return null;
        var i = 0;
        foreach (var item in Enumerate(source))
            if (i++ == index) return item;
        return null;
    }

    private static IEnumerable<object> Enumerate(object? source)
    {
        if (source is not IEnumerable seq) yield break;
        foreach (var item in seq)
            if (item != null) yield return item;
    }
}
