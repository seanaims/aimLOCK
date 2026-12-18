using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Numerics;

using DeadworksManaged.Api;

namespace aimLOCK;

/* Match Data */

public sealed class DuelMatch
{
    public bool CountdownActive;
    public int CountdownGeneration;
    public bool ArenaInitialized;
    public bool Finished;
    public string? ForfeitingPlayer;
    public MatchQueueType QueueType;
    public string Player1 = "";
    public string Player2 = "";
    // Duel items each player owned before the match; these are kept when it ends.
    public HashSet<string> Player1ItemsBeforeMatch = new();
    public HashSet<string> Player2ItemsBeforeMatch = new();
    public int Score1;
    public int Score2;
    public bool CombatActive;
    public ulong Player1SteamId;
    public ulong Player2SteamId;
    public string Player1DisplayName = "";
    public string Player2DisplayName = "";
    public int Player1AccuracyShots;
    public int Player1AccuracyHits;
    public int Player1AccuracyHeadHits;
    public int Player2AccuracyShots;
    public int Player2AccuracyHits;
    public int Player2AccuracyHeadHits;
    public bool HistoryRecorded;

    public int ArenaIndex;
    // Lifesteal both players agreed on for this duel (/duel ... ls N); null = the
    // server's duel lifesteal.
    public float? LifestealPercent;
    // Whether players may buy items during this duel (both had /ab on when it started).
    // Bot matches always allow it.
    public bool BuyingAllowed;
    public Vector3 ArenaPosition;
}

public sealed class MatchHistoryEntry
{
    public DateTimeOffset PlayedAt { get; set; }
    public string OpponentName { get; set; } = "";
    public string QueueType { get; set; } = "";
    public bool PlayerWon { get; set; }
    public int PlayerScore { get; set; }
    public int OpponentScore { get; set; }
    public int PlayerShots { get; set; }
    public int PlayerHits { get; set; }
    public int OpponentShots { get; set; }
    public int OpponentHits { get; set; }
}

public sealed class PlayerRecord
{
    public ulong SteamId { get; set; }
    public string LastKnownName { get; set; } = "";
    public string TimeZoneId { get; set; } = "UTC";
    public bool PingBasedMatchmakingEnabled { get; set; } = true;
    public bool HandicapEnabled { get; set; }
    // The player's own duel lifesteal percent from /handicap. Null with HandicapEnabled
    // set is an old on/off handicap (10 points under the duel value).
    public float? HandicapLifestealPercent { get; set; }

    public int Wins { get; set; }
    public int Losses { get; set; }
    public int AccuracyShots { get; set; }
    public int AccuracyHits { get; set; }
    public int AccuracyHeadHits { get; set; }
}

/* Queue Data */

public enum MatchQueueType
{
    Ranked,
    Unranked
}

public sealed record QueueEntry(ulong SteamId)
{
    public DateTimeOffset EnqueuedAt { get; init; } = DateTimeOffset.UtcNow;
}
