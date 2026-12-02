# Replay journal: replay_version 10 (co-op)

The replay journal is a JSON-lines file per run in `%APPDATA%\SpireCodex\replays\`, one
object per line, `t` naming the row kind (see `Code/Replay/ReplayHooks.cs`,
`ReplayRecorder.cs` and the row helpers next to them). Version 10 makes a co-op journal
describe **every** player from one player's machine, so a replayer can drive the teammate as
well as the local player. The teammate needs no mod.

STS2 co-op runs in lockstep: each teammate decision reaches this client as a network message
and is applied to this client's copy of the teammate, so the combat and run hooks already fire
for both players. v10 says whose each row is and stops dropping the teammate's rows.

## Compatibility

- Only fields and row kinds are **added**. No existing field changes name or meaning, with one
  co-op-only correction: a row's `decision_id` no longer points at the other player's
  decision (see "Decision links in co-op").
- Every addition is written in co-op only (`player_count` > 1), except the header's
  `modifier_props`, the `replayed` header flag and the `handed_off` row (below). A single-player
  journal is what v9 wrote, apart from `"replay_version":10`, those three and the rows restored
  under "Also fixed in v10" (rows v9 meant to write but could not on v0.114).
- spire-codex.com rejects a `replay_version` it does not know (400 `bad_header`); the client
  keeps the journal and retries, so the server needs 10 on its allowlist.
- No Steam id or net id is written anywhere. Players are named by slot.

## Player identity

| Field | Meaning |
| --- | --- |
| `mine` | (existing) the row's player is the local player (the machine that wrote the journal). |
| `player_slot` | the row's player's index in `RunState.Players` (`RunState.GetPlayerSlotIndex`). Stable for the run and the same on every machine. Named `player_slot` because `slot` already means a shop or potion slot on `buy`, `buy_start`, `shop` and potion rows. |

A row gets `mine` + `player_slot` wherever its player can be read. Rows that wrote `mine` in v9
keep writing it exactly as before (including `mine:false` when the player could not be read);
`player_slot` is added next to it.

For a field that names a creature (`src`, `dst`, `tgt`, `target`), co-op rows add:

| Field | When |
| --- | --- |
| `<f>_mine`, `<f>_player_slot` | the creature is a player (`src:"player"`, `dst:"player"`, or a character id such as `tgt:"DEFECT"` on power rows). |
| `<f>_owner_mine`, `<f>_owner_slot` | the creature is a player's pet (`Creature.PetOwner`). |

Nothing is added for monsters.

## Header

New field `players` (co-op only), one entry per player in slot order:

```json
"players": [
  {"player_slot": 0, "mine": true,  "character": "DEFECT", "hp": 75, "max_hp": 75, "gold": 99,
   "starting_deck": [{"c": 1, "id": "STRIKE_DEFECT", "up": 0, "added_floor": 1}, ...],
   "starting_relics": ["CRACKED_CORE"], "relics": [{"id": "CRACKED_CORE"}],
   "potions": [{"slot": 0}, {"slot": 1}, {"slot": 2}],
   "unlock_state": {"unlocked_epochs": [...], "encounters_seen": [...], "number_of_runs": 12}},
  {"player_slot": 1, "mine": false, ...}
]
```

`starting_deck`, `relics` and `potions` have the same shape as the header's own fields. The
header's top-level `character`, `starting_deck`, `starting_relics`, `relics`, `potions` stay the
local player's. Card `c` ids are shared across players (one counter per journal), so a
teammate's `c` values in later rows match the ones listed here.

`unlock_state` is that player's own unlock state (`Player.UnlockState`), the same shape as the header's
top-level `unlock_state`, which stays the local player's. Card offers (rewards, shops, Neow bundles such as Scroll
Boxes) use the owning player's unlocks, and co-op players' unlocks differ: the game fills each from that
player's own profile through the lobby and keeps it in the run save. A replay that gives every player the
local player's unlocks can offer a teammate different cards (seen with the Fool, whose card pool depends on its
epochs). Omitted for a player whose state cannot be read.

### `modifier_props` (every run with a modifier that has settings)

A list beside `modifiers`, same order and length: each entry is that modifier's saved settings in the
shape the run save and the run-history file write as `modifiers[].props`, or `null` when it has none.
Left out when no modifier has settings.

```json
"modifiers": ["SEALED_DECK", "CHARACTER_CARDS"],
"modifier_props": [null, {"model_ids": [{"name": "CharacterModel", "value": "CHARACTER.REGENT"}]}]
```

Groups: `ints`, `bools`, `strings`, `int_arrays`, `model_ids` (model IDs as `CATEGORY.ENTRY`), each a list
of `{name, value}` with the game's property names. Card and card-array properties are not written.

Why: `modifiers` names a modifier, not its settings. A custom run's "character cards" modifier needs the
character whose cards it adds (`CharacterCards.CharacterModel`; the game throws without it), and before
this only the run-history file of the computer that played the run had it. Confirmed from the v0.114.0
game code: `CharacterCards` is the only modifier with a saved setting. A list beside the ids rather than a
map by id, because a custom run can hold one modifier twice with different settings. The values come from
the game's own `ModifierModel.ToSerializable().Props`. Cairn Recorder writes the same settings in its tapes
(spgn-spec E10). Not yet seen in a played run; covered by `ModifierPropsRowTests`.

## Cairn Playback replays (every run)

While Cairn Playback replays a recording (its `PlaybackStatus.IsReplaying`, read by reflection; without
that mod nothing changes), the run is not one the player played:

- Its journal goes to `replays\replaying\`, not `replays\`, with header `"replayed": true`, and competitive
  mode is not started for it (no competitive start request).
- If the replay hands the run to the player (Take over, or a replayed in-progress recording reaching its
  resume point), a `handed_off` row is written: `source` (the replayed file's name), `last_record` (index of
  the last record the replay performed, in Cairn Playback's record numbering), `reason`. The journal goes on
  as the player plays. When the run ends, it moves into `replays\`: one journal of the whole branched run,
  replayable from its start, because the lines before the hand-off were written from the live game as for
  any run.
- A replay that ends without a hand-off leaves no journal: the held one is deleted. Held journals found at
  launch are kept if they had a `handed_off` row (then recovered as interrupted), else deleted.
- Neither is uploaded: the replayed run does not save, so it has no `.run` file to pair with.

Cairn Recorder does the same for tapes (spgn-spec E11) but copies the replayed tape's records into the
branched tape at the hand-off. The journal cannot do that: its card `c` ids, decision ids and creature slots
come from this mod's own counters bound to live objects, which copied lines would not set up, and a
replayed `.spgn` tape has no journal lines to copy. So the journal records the replay itself and keeps it.
Not yet seen in the game; `PlaybackLinkTests` cover the reflection link.

## `resume` and `end`

- `resume` gets `players` (co-op only): one entry per player with `player_slot`, `mine`,
  `character`, `hp`, `max_hp`, `gold`, `deck` (shape of a `deck` row's `cards`), `relics`,
  `potions` and `unlock_state` (as in the header): the state the run reloaded into, so a replay
  can resync the teammate after a save-and-quit. The row's own top-level fields stay the local player's.
- `end` gets `final_players` (co-op only): `player_slot`, `mine`, `character`, `hp`, `max_hp`,
  `gold`, `final_deck`, `final_relics` (relic ids). When the run is already gone as the row is
  written (the player left it), it holds only the teammate's last `peer_deck` as `final_deck`,
  with no hp, gold or relics.
- `end` gets `victory: true` when the game won the run (`RunManager.OnEnded(isVictory: true)`,
  from The Architect's Proceed). Absent otherwise. Single-player and co-op.

### After a win

Once a run is won, the game kills every player (`RunManager.GuaranteeKillAllPlayers`, one
`CreatureCmd.Kill` per player, 0.25-0.5 s apart) before the game-over screen. So a won run
ends with one `death` row per player. Those rows carry `cause: "run_won"`; they are not
losses. The `end` row's `hp` and each `final_players` entry's `hp` are the hp at the win, not
the 0 left after the kills. Before this, whether `end.hp` read 0 depended on whether the last
poll landed before or after the kills. With three players it read 0 for everyone, and in solo
it usually read the real hp.

Abandoning does the same (`RunManager.AbandonInternal` sets `IsAbandoned`, then kills every
player), on the host and on every client. Those `death` rows carry `cause: "run_abandoned"`.
Single-player and co-op.

## Rows that now carry `mine` + `player_slot`

| Row | Player |
| --- | --- |
| `play` | the card's owner. Also `target_mine`/`target_player_slot` when the target is a player. |
| `draw`, `discard`, `exhaust`, `generate` | the card's owner. |
| `draw_order` | the player whose draw pile it is. **New in co-op:** one `draw_order` row per player at combat start, the local player's first (v9 wrote only the local one). |
| `turn` (side `player`) | the player whose turn started. |
| `potion_start`, `potion_used`, `potion_got`, `potion_dropped` | the potion's owner. Also `target_*` for a player target. |
| `relic` | the player who obtained it. |
| `acquire`, `upgrade`, `downgrade`, `enchant`, `transform`, `remove` | the card's owner. |
| `resolve` | the player who took the reward. |
| `rest` (heal/smith rows outside the rest-site funnel) | the player. |
| `decision` | card reward, deck selection, relic reward and event pages: the player deciding. Rest-site decisions: the local player. Map and treasure decisions are shared and carry none. |
| `outcome` | card reward skip and reroll, deck selection, relic reward skip, event choice: the deciding player. |
| `deck`, `shop` | always the local player (`mine:true`). The teammate's are `peer_deck` and `peer_shop`. |
| `arrow` | the slot's owner (see below). |
| `afflict`, `unafflict`, `play_blocked`, `shuffle`, `flush`, `energy`, `stars`, `forge`, `orb_*`, `gold`, `hp`, `max_hp`, `pick`, `buy_start`, `buy`, `relic_lost`, `relic_counter`, `console`, treasure `outcome` | had `mine` in v9; `player_slot` is added. |

## Creature ownership

| Row | Fields added |
| --- | --- |
| `hit` | `src_*`, `dst_*` |
| `hp_loss` | `dst_*` (the player who lost hp) |
| `hp`, `max_hp` | `dst_*` (alongside the existing `mine`) |
| `block` | `src_*` (the creature whose block changed) |
| `power`, `power_negated` | `src_*`, `tgt_*` |
| `power_lost` | `tgt_*` |
| `attack` | `src_*` |
| `death` | `tgt_*` |

A pet on `combat_start` (`enemies`, `allies`) and on `spawn` rows gets `owner_mine` and
`owner_slot`, so its owner is known from the start, before any `hit` or `power` row names it.

## Decision links in co-op

`decision_id` on `remove`, `buy`, `resolve`, `acquire` (and its `option_index`), `upgrade`,
`downgrade`, `transform`, `relic`, `relic_lost` and `relic_counter` links a row to the
decision open when it happened. In v9 co-op a teammate's row could take the local player's
open decision (a teammate's smith upgrade linked to your rest decision). From v10 a row links
only to a decision of the same player or to a shared one (map, treasure); otherwise
`decision_id` is absent. Single-player journals are unaffected.

A teammate's event choice is kept apart from the local decision state, so what it grants them
(the event's `acquire`, `relic`, `upgrade`, `remove`...) links to their own event decision: the
one their last `outcome` in that room named. That holds until they leave the room, and only when
no other decision of theirs matched the row.

## The teammate's events and Crystal Sphere

v9 dropped every event and Crystal Sphere row whose owner was not the local player. v10 writes
them, with `mine:false` and the teammate's `player_slot`:

- `decision` (decision_type `event`) for each page of the teammate's event, with its own
  `decision_id` and the teammate's own `page_index` count.
- `outcome` (decision_type `event`) when the teammate chooses, linked to that decision.

A teammate's event state is kept apart from the local player's, so the local decision ids that
`upgrade`, `relic`, `transform` etc. link to are unchanged.

`sphere_dig`, `sphere_reveal`, `sphere_end` are no longer filtered and carry `mine` +
`player_slot`. The teammate's minigame runs on their own machine, though, so their result
usually arrives only as the `CrystalSphereRewardsMessage` `peer_msg` row below.

## `arrow` (The Fool)

v9 recorded only the local player's arrow slots. v10 records every player's: a `start` row per
player with slots at combat start (the local player's first), and `gain`, `shot`,
`empty_shot`, `impale`, `dislodge`, `retrieve`, `destroy` rows for any owner, each with `mine` +
`player_slot`. `slot` and the other slot fields are indexes into that owner's own slots.

## `peer_deck` (new row)

```json
{"t":"peer_deck","player_slot":1,"mine":false,"cards":[{"c":44,"id":"STRIKE_DEFECT","up":0,...}]}
```

The teammate's whole deck, written whenever it changes (a card added, removed, transformed,
upgraded or enchanted). `cards` has the shape of a `deck` row's. It is a separate kind because
`deck` stays the local player's deck (the save-and-quit remap reads the last `deck` row). The
header's `players[].starting_deck` is the baseline; the first `peer_deck` is the first change.

## `peer_msg` (new row)

One row per teammate decision message this client applies, written as it is handed to the
game's handlers (`RunLocationTargetedMessageBuffer.CallHandlersOfType`), before the rows the
handler causes (the teammate's `buy`, `relic`, `gold`...). Messages are applied in the order
they were received; one that arrives for a room this client has not entered yet is applied on
entering it.

| Field | Meaning |
| --- | --- |
| `msg` | the message class, e.g. `RewardSelectedMessage`. |
| `sender_slot` | the sender's `player_slot`. |
| `mine` | false (the local player's own choices never pass through here). |
| `location` | the message's run location as `act_index:col,row:room_id`; an absent part is empty (`"0:3,0:"`, `"1::"`). |

Per message:

| `msg` | Extra fields |
| --- | --- |
| `RewardSelectedMessage` | `set_id`, `reward_index` |
| `RewardSetSkippedMessage` | `set_id` |
| `RewardObtainedMessage` | `reward_type` (snake_case `RewardType`), `card`, `potion`, `relic` (bare ids), `gold`, `skipped` |
| `MerchantEntryPurchasedMessage` | `entry_id`: `MerchantEntry.Id` in the sender's own inventory, the same `entry_id` as the teammate's `buy_start`/`buy` row that follows |
| `OptionIndexChosenMessage` | `option_type` (`event` or `rest_site`), `option_index` |
| `VotedForSharedEventOptionMessage` | `option_index`, `page_index` |
| `SharedEventOptionChosenMessage` | `option_index`, `page_index` (from the host, on a client) |
| `GoldLostMessage` | `gold_lost` |
| `CrystalSphereRewardsMessage` | `rewards`: `[{type, card_rarity, potion_rarity, big_gold}]` |
| `RestSiteSkippedMessage`, `CardRemovedMessage`, `TreasureChestOpenedMessage` | none |

A message type this list does not know still gets a row with `msg`, `sender_slot` and
`location`. Not written: `RestSiteOptionHoveredMessage` (cosmetic) and the combat action
messages (`ActionEnqueuedMessage`, `RequestEnqueueActionMessage`, `HookActionEnqueuedMessage`,
`RequestEnqueueHookActionMessage`, `ResumeActionAfterPlayerChoiceMessage`,
`RequestResumeActionAfterPlayerChoiceMessage`), whose effects the combat rows already record
for both players (and which can carry the local player's own actions as well).

### Teammate shop buys

A teammate's purchase now reads as `peer_msg` (`MerchantEntryPurchasedMessage`, `entry_id`)
followed by `buy_start` and `buy` with `mine:false`, the teammate's `player_slot`, and (as in
v9) `kind`, `slot` (the entry's index in the teammate's own inventory), `id`, `entry_id`,
`entry_class`, `cost_current` and `gold_on_hand`. Match on `entry_id` (or `kind` + `slot` +
`id`), not on price. The teammate's stock is the `peer_shop` row below.

## `peer_shop` (new row)

The teammate's own merchant inventory (`MerchantSynchronizer.GetInventoryFor`), shaped like
`shop` (`gold` is the teammate's, then `removal_cost`, `removal_stocked`, `cards`, `relics`,
`potions`, `blitz`, `blitz_choices_left`) plus `player_slot` and `mine:false`. Written while
this client is at the merchant, whenever that inventory changes, so `slot` on the teammate's
`buy` rows indexes into it. Like `shop`, it does not list `entry_id`s.

## Action stream (new rows)

The game's own replay events, for the whole run and every player, so a co-op run can be
replayed from one player's journal. The game records these in `CombatReplayWriter`
(`replays/latest.mcr`, latest combat only); in `NetGameType.Replay` it feeds them back through
`ActionQueueSet.EnqueueWithoutSynchronizing`, `ActionQueueSynchronizer.GetHookActionForId`,
`ActionQueueSet.ResumeActionWithoutSynchronizing` and `PlayerChoiceSynchronizer.ReceiveReplayChoice`.
The journal writes the same events from the same writer methods (`RecordGameAction`,
`RecordActionResume`, `RecordPlayerChoice`, `RecordChecksum`, `RecordInitialState`), before the
writer's in-combat filter, so out-of-combat actions (map votes, relic picks, next-act votes,
potions) are included. Rows appear in the order the game raised them: an action when it is
**enqueued**, which is before the `play`, `potion_used`... rows its execution writes.
Co-op only, like the rest of v10.

Values keep the game's field names in snake_case (`targetId` -> `target_id`) and the game's
values: ids are the game's ids, enums are their names, a `ModelId` is `"CATEGORY.ENTRY"`
(`ModelId.Deserialize`). Two conversions:

- **Players are slots.** Every player id (`ulong`) is written as that player's `player_slot`
  under a `_slot` key (`targetPlayerId` -> `target_player_slot`, `playerId` -> `player_slot`,
  `mutableCardOwner` -> `mutable_card_owner_slot`), and left out when unknown. No net id is
  written.
- **Cards carry the journal's handle too.** A `NetCombatCard` is
  `{ combat_card_index, c, id }`: the game's `CombatCardIndex`, plus the journal card handle
  `c` (as on `play`/`draw`) and the bare card id when the card is known. A `NetDeckCard` is
  `{ deck_index }`. A `CardModel` is `{ model_id, c }`, `c` only for a mutable card.

| Row | Fields |
| --- | --- |
| `action` | `action_id` (`GameAction.Id`), `action_type` (`GameActionType`), `mine`/`player_slot` (the owner), `net_action` (the `INetAction` type, e.g. `NetPlayCardAction`, `NetUsePotionAction`, `NetEndPlayerTurnAction`, `NetVoteForMapCoordAction`, `NetPickRelicAction`), `args` (that struct's fields). For readers: `c` and `id` (the card of a `NetPlayCardAction`), and `target_cid` or `target_mine`/`target_player_slot` (the creature `args.target_id` names). An action the game cannot record (`RecordableToReplay` false) has `recordable: false` and no `args`. |
| `hook_action` | `action_id`, `hook_id` (`GenericHookGameAction.HookId`), `action_type`, `mine`/`player_slot` (the hook's owner). The action is not serialized: every client computes it (`HookActionEnqueuedMessage`). |
| `action_resume` | `action_id`: the action resumed after a player choice. `new_action_id`: the id the game gives it on resuming (`ActionQueueSet.ResumeActionWithoutSynchronizing` takes the next action id), so the `action` ids that follow skip that one. |
| `choice` | `choice_id`, `mine`/`player_slot` (the choosing player), `choice_type` (`PlayerChoiceType`), `result` (the `NetPlayerChoiceResult`: `type`, `canonical_cards`, `combat_cards`, `deck_cards`, `mutable_cards`, `mutable_card_owner_slot`, `indexes`, `player_slot`). Every player's choices, the local player's included; `pick` rows stay as they were for readers. |
| `checksum` | `checksum_id`, `checksum` (`NetChecksumData`) and `context`: the game's state checksums, so a replayer can tell where it diverged. |
| `replay_ids` | at every map point entry (`RecordInitialState`; an event's combat in the same map point gets none), and right after each `resume` row with `at: "resume"`: `next_action_id`, `next_hook_id`, `next_checksum_id`, `choice_ids` (per player, `PlayerChoiceSynchronizer.ChoiceIds`) and `reward_ids` (`RewardsSetSynchronizer.GetNextRewardIds`): the counters to fast-forward to before feeding the rows that follow. The counters restart when a save is loaded, and a host loading a co-op save records no start point of its own, so the resume row is the only one telling a reader that the ids start again at 0. |

`args` per `net_action`, from v0.114:

| `net_action` | `args` |
| --- | --- |
| `NetPlayCardAction` | `card`, `model_id`, `target_id` |
| `NetUsePotionAction` | `potion_index`, `target_id`, `target_player_slot`, `enqueued_in_combat` |
| `NetDiscardPotionGameAction` | `potion_slot_index`, `was_enqueued_in_combat` |
| `NetEndPlayerTurnAction`, `NetUndoEndPlayerTurnAction` | `turn_number` |
| `NetReadyToBeginEnemyTurnAction` | none |
| `NetVoteForMapCoordAction` | `source` (`act_index`, `coord`), `destination` (`map_generation_count`, `coord`) |
| `NetMoveToMapCoordAction` | `destination` (`col`, `row`) |
| `NetPickRelicAction` | `relic_index`, `round_index` |
| `NetVoteToMoveToNextActAction` | `current_act_index` |
| `NetConsoleCmdGameAction` | `cmd`, `in_combat` |

Out of combat, the teammate's reward, shop, event and rest decisions stay as `peer_msg` rows
(they are messages, not queued actions). The start state of a combat is `combat_start`
(`rng_state`) and the per-player rows before it.

## Also fixed in v10

- Treasure `outcome` rows: v0.114 added a third parameter to
  `TreasureRoomRelicSynchronizer.OnPicked`, so the v9 patch never matched and no treasure pick
  was written. v10 patches the three-argument form.
- `death` rows: v0.114 inserted a `CardModel? source` argument into `Hook.AfterDeath`, before
  `wasRemovalPrevented`, and the v9 patch failed to apply ("invalid program"), so no `death`
  row was written. v10 reads `removal_prevented` from the arguments by type.
- `effect` on `hit` rows (the power or relic behind a hit with no card and no dealer): v0.114
  moved the `CreatureCmd.Damage` funnel to an 8-parameter `IEnumerable<DamageTargetData>`
  overload, so the v9 patch found nothing. v10 patches that overload.
- `selector` on `pick` rows: v0.114 replaced the static `CardSelectCmd.Selector` with one
  selector stack per player (`RunManager.Instance.CardSelectorStack.GetSelector(player)`).
  v10 reads the picking player's stack; `"human"` still means no automated selector.
- `acquire` after a card reward was taken: the taken reward's offers stayed matchable, so a later
  card with the same id (a shop buy floors later, an event card) was written as `source:"reward"`
  with that old `decision_id`. A reward a card resolved is no longer matched again. In co-op the
  other player's still-open card reward keeps its place, so their pick still links to it; before,
  the first pick pushed it out and the second player's card read `source:"granted"`.
- `end.final_players` after save and quit: written from the last in-run state; v10 first
  checked co-op after the game had already left the run and wrote none.
- `end` after a teammate's death in co-op: any player's death set `terminal_reason: "death"`,
  `is_game_over: true` and `hp: 0`, though a dead teammate is revived and the run carries on.
  In co-op only the local player's death counts now. Single-player is unchanged.
- Card reward `skip` outcomes in co-op: leaving a room skips every reward set nobody opened, and
  a teammate's skip runs on this machine too. Each wrote `outcome:"skip"` with `decision_id:0`
  and no `decision_type`, and a teammate's skip closed the local player's open card reward. A
  co-op skip is now written only for an open card reward of that same player.
  Single-player is unchanged.
- Treasure in co-op (not a fix, a reading note): every pick a player makes before the chest
  resolves is its own `outcome` row, repeats and changes included, so the last row per
  `player_slot` is that player's final pick. When two players pick the same relic the game
  settles it and the other gets a different relic, so what each player got is their `relic` row
  with the treasure's `decision_id`, not their last `outcome`.

## Not recorded for the teammate

- The combat action messages listed under `peer_msg` are not written as `peer_msg`: the
  action stream (`action`, `hook_action`, `action_resume`, `choice`) records the same actions
  for both players, from the action queue.
- Whether this client sees the cards a teammate was offered as a card reward, or only the one
  they took (`RewardObtainedMessage`), is still to be checked in game.
