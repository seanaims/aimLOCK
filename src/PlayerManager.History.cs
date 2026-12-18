using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

using DeadworksManaged.Api;

namespace aimLOCK;

public partial class PlayerManager
{
    private const int MaxMatchHistoryEntries = 5;
    public const string MatchHistoryFileName = "match_history.json";
    private static readonly string MatchHistoryFilePath =
        JsonStore.PathFor(MatchHistoryFileName);
    private readonly Dictionary<ulong, List<MatchHistoryEntry>> matchHistory =
        new();

    public void LoadMatchHistory()
    {
        try
        {
            var loaded = JsonStore.Load(
                MatchHistoryFilePath,
                () => new Dictionary<ulong, List<MatchHistoryEntry>>()
            );

            matchHistory.Clear();
            foreach (var pair in loaded)
            {
                if (pair.Value == null)
                    continue;

                matchHistory[pair.Key] = pair.Value
                    .OrderByDescending(entry => entry.PlayedAt)
                    .Take(MaxMatchHistoryEntries)
                    .ToList();
            }

            Console.WriteLine(
                $"Loaded match history for {matchHistory.Count} players."
            );
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to load match history: {ex}");
        }
    }

    private void RecordMatchHistory(DuelMatch match)
    {
        if (match.HistoryRecorded)
            return;

        match.HistoryRecorded = true;
        DateTimeOffset playedAt = DateTimeOffset.UtcNow;
        string queueType = match.QueueType.ToString();
        bool player1Won = DidPlayer1Win(match);
        bool recordsChanged = false;

        if (match.Player1SteamId != 0)
        {
            AddLifetimeAccuracy(
                match.Player1SteamId,
                match.Player1DisplayName,
                match.Player1AccuracyShots,
                match.Player1AccuracyHits,
                match.Player1AccuracyHeadHits
            );
            recordsChanged = true;
            AddMatchHistoryEntry(
                match.Player1SteamId,
                new MatchHistoryEntry
                {
                    PlayedAt = playedAt,
                    OpponentName = match.Player2DisplayName,
                    QueueType = queueType,
                    PlayerWon = player1Won,
                    PlayerScore = match.Score1,
                    OpponentScore = match.Score2,
                    PlayerShots = match.Player1AccuracyShots,
                    PlayerHits = match.Player1AccuracyHits,
                    OpponentShots = match.Player2AccuracyShots,
                    OpponentHits = match.Player2AccuracyHits
                }
            );
        }

        if (match.Player2SteamId != 0)
        {
            AddLifetimeAccuracy(
                match.Player2SteamId,
                match.Player2DisplayName,
                match.Player2AccuracyShots,
                match.Player2AccuracyHits,
                match.Player2AccuracyHeadHits
            );
            recordsChanged = true;
            AddMatchHistoryEntry(
                match.Player2SteamId,
                new MatchHistoryEntry
                {
                    PlayedAt = playedAt,
                    OpponentName = match.Player1DisplayName,
                    QueueType = queueType,
                    PlayerWon = !player1Won,
                    PlayerScore = match.Score2,
                    OpponentScore = match.Score1,
                    PlayerShots = match.Player2AccuracyShots,
                    PlayerHits = match.Player2AccuracyHits,
                    OpponentShots = match.Player1AccuracyShots,
                    OpponentHits = match.Player1AccuracyHits
                }
            );
        }

        if (match.Player1SteamId == 0 && match.Player2SteamId == 0)
            return;

        if (recordsChanged)
            SaveRecords();

        try
        {
            JsonStore.Save(MatchHistoryFilePath, matchHistory);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Failed to save match history: {ex}");
        }
    }

    private void AddLifetimeAccuracy(
        ulong steamId,
        string playerName,
        int shots,
        int hits,
        int headHits
    )
    {
        if (!server.PlayerRecords.TryGetValue(steamId, out var record))
        {
            record = new PlayerRecord
            {
                SteamId = steamId,
                LastKnownName = playerName
            };
            server.PlayerRecords[steamId] = record;
        }

        record.LastKnownName = playerName;
        record.AccuracyShots += Math.Max(0, shots);
        record.AccuracyHits += Math.Max(0, hits);
        record.AccuracyHeadHits += Math.Max(0, headHits);
    }

    private void AddMatchHistoryEntry(
        ulong steamId,
        MatchHistoryEntry entry
    )
    {
        if (!matchHistory.TryGetValue(steamId, out var entries))
            matchHistory[steamId] = entries = new List<MatchHistoryEntry>();

        entries.Insert(0, entry);
        if (entries.Count > MaxMatchHistoryEntries)
            entries.RemoveRange(
                MaxMatchHistoryEntries,
                entries.Count - MaxMatchHistoryEntries
            );
    }

    public void MatchHistoryCommand(Caller caller)
    {
        var player = caller.Player;
        if (player == null)
        {
            caller.Reply("You must be a player to view match history.");
            return;
        }

        if (
            !matchHistory.TryGetValue(player.PlayerSteamId, out var entries) ||
            entries.Count == 0
        )
        {
            caller.Reply("You have no recorded matches yet.");
            return;
        }

        caller.Reply("Your last 5 matches:");
        for (int i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            string result = entry.PlayerWon ? "W" : "L";
            string playedAt = entry.PlayedAt.ToString(
                "HH:mm 'UTC'",
                CultureInfo.InvariantCulture
            );
            caller.Reply(
                $"{i + 1}. {playedAt} | {entry.QueueType} | {result} vs " +
                $"{entry.OpponentName} | {entry.PlayerScore}-{entry.OpponentScore} | " +
                $"Accuracy {FormatAccuracy(entry.PlayerHits, entry.PlayerShots)} " +
                $"vs {FormatAccuracy(entry.OpponentHits, entry.OpponentShots)}"
            );
        }
    }

    private static string FormatAccuracy(int hits, int shots)
    {
        int accuracyDenominator = Math.Max(shots, hits);
        return accuracyDenominator == 0
            ? "N/A"
            : $"{Math.Round(hits * 100.0 / accuracyDenominator):0}%";
    }
}
