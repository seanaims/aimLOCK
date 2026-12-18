using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace aimLOCK;

public sealed class RankedEloManager
{
    public const int InitialRating = 1000;
    public const int KFactor = 32;

    public static RankedEloTag GetRankTag(int rating) =>
        rating switch
        {
            >= 1600 => new("Capo", 0xFFFFFFFF, 0xFFFF0000, 0xFFFF0080, 3),
            >= 1500 => new("Kingpin", 0xFFFF0000, 0xFFFF0040, 0xFFFF0080, 3),
            >= 1400 => new("Hitman", 0xFFFFFF55, 0xFFFFFF55, 0xFFFFFF55, 1),
            >= 1300 => new("Enforcer", 0xFF00FFFF, 0xFF00FFFF, 0xFF00FFFF, 1),
            >= 1200 => new("Bruiser", 0xFFFFFFFF, 0xFFFFFFFF, 0xFFFFFFFF, 1),
            >= 1100 => new("Rookie", 0xFF2A2AA5, 0xFF2A2AA5, 0xFF2A2AA5, 1),
            _ => new("Pigeon", 0xFF808080, 0xFF808080, 0xFF808080, 1)
        };

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly object syncRoot = new();
    private readonly string dataFilePath;
    private Dictionary<string, StoredPlayer> players;

    public RankedEloManager(string? dataFilePath = null)
    {
        this.dataFilePath = dataFilePath == null
            ? JsonStore.PathFor("ranked-elo.json")
            : Path.GetFullPath(dataFilePath);
        players = LoadPlayers();
    }

    public readonly record struct RankedEloTag(
        string Name,
        uint StartColorABGR,
        uint MiddleColorABGR,
        uint EndColorABGR,
        int ColorStopCount
    )
    {
        public string Text => Name == "Capo"
            ? "[CAPO ★]"
            : $"[{Name.ToUpperInvariant()}]";
    }

    public RankedEloStats GetStats(string steamId64, string playerName)
    {
        string playerId = ValidateSteamId(steamId64, nameof(steamId64));
        ArgumentException.ThrowIfNullOrWhiteSpace(playerName);

        lock (syncRoot)
        {
            if (players.TryGetValue(playerId, out var player))
                return ToStats(playerId, player);

            return new RankedEloStats(
                playerName,
                InitialRating,
                0,
                0,
                ulong.Parse(playerId, CultureInfo.InvariantCulture)
            );
        }
    }

    public IReadOnlyList<RankedEloStats> GetLeaderboard(int limit)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

        lock (syncRoot)
        {
            return players
                .Where(player => player.Key != ulong.MaxValue.ToString(
                    CultureInfo.InvariantCulture
                ))
                .Select(player => ToStats(player.Key, player.Value))
                .OrderByDescending(player => player.Rating)
                .ThenByDescending(player => player.Wins + player.Losses)
                .ThenBy(player => player.PlayerName, StringComparer.OrdinalIgnoreCase)
                .Take(limit)
                .ToArray();
        }
    }

    public IReadOnlyList<string> FindPlayerIdsByName(string playerName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(playerName);

        lock (syncRoot)
        {
            return players
                .Where(player =>
                    player.Key != ulong.MaxValue.ToString(
                        CultureInfo.InvariantCulture
                    ) &&
                    string.Equals(
                        player.Value.PlayerName,
                        playerName,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                .Select(player => player.Key)
                .ToArray();
        }
    }

    public IReadOnlyList<string> FindPlayerIdsStartingWith(string namePrefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(namePrefix);

        lock (syncRoot)
        {
            return players
                .Where(player =>
                    player.Key != ulong.MaxValue.ToString(
                        CultureInfo.InvariantCulture
                    ) &&
                    player.Value.PlayerName.StartsWith(
                        namePrefix,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                .Select(player => player.Key)
                .ToArray();
        }
    }

    public void ResetRating(
        string steamId64,
        string playerName)
    {
        string playerId = ValidateSteamId(steamId64, nameof(steamId64));
        ArgumentException.ThrowIfNullOrWhiteSpace(playerName);

        lock (syncRoot)
        {
            players.TryGetValue(playerId, out var existingPlayer);
            var updatedPlayers = new Dictionary<string, StoredPlayer>(
                players,
                StringComparer.Ordinal
            )
            {
                [playerId] = new StoredPlayer
                {
                    PlayerName = playerName,
                    Rating = InitialRating,
                    Wins = 0,
                    Losses = 0
                }
            };

            SavePlayers(updatedPlayers);
            players = updatedPlayers;
        }
    }

    public void ResetRecord(
        string steamId64,
        string playerName)
    {
        string playerId = ValidateSteamId(steamId64, nameof(steamId64));
        ArgumentException.ThrowIfNullOrWhiteSpace(playerName);

        lock (syncRoot)
        {
            players.TryGetValue(playerId, out var existingPlayer);
            var updatedPlayers = new Dictionary<string, StoredPlayer>(
                players,
                StringComparer.Ordinal
            )
            {
                [playerId] = new StoredPlayer
                {
                    PlayerName = playerName,
                    Rating = existingPlayer?.Rating ?? InitialRating,
                    Wins = 0,
                    Losses = 0
                }
            };

            SavePlayers(updatedPlayers);
            players = updatedPlayers;
        }
    }

    public int ChangeRating(
        string steamId64,
        string playerName,
        int amount
    )
    {
        string playerId = ValidateSteamId(steamId64, nameof(steamId64));
        ArgumentException.ThrowIfNullOrWhiteSpace(playerName);
        if (amount == 0)
            throw new ArgumentOutOfRangeException(nameof(amount));

        lock (syncRoot)
        {
            players.TryGetValue(playerId, out var existingPlayer);
            int currentRating = existingPlayer?.Rating ?? InitialRating;
            int updatedRating = (int)Math.Clamp(
                (long)currentRating + amount,
                0L,
                int.MaxValue
            );
            var updatedPlayers = new Dictionary<string, StoredPlayer>(
                players,
                StringComparer.Ordinal
            )
            {
                [playerId] = new StoredPlayer
                {
                    PlayerName = playerName,
                    Rating = updatedRating,
                    Wins = existingPlayer?.Wins ?? 0,
                    Losses = existingPlayer?.Losses ?? 0
                }
            };

            SavePlayers(updatedPlayers);
            players = updatedPlayers;
            return updatedRating;
        }
    }

    public EloMatchResult RecordMatchResult(
        string player1SteamId64,
        string player1Name,
        string player2SteamId64,
        string player2Name,
        bool player1Won)
    {
        string player1Id = ValidateSteamId(
            player1SteamId64,
            nameof(player1SteamId64)
        );
        string player2Id = ValidateSteamId(
            player2SteamId64,
            nameof(player2SteamId64)
        );
        ArgumentException.ThrowIfNullOrWhiteSpace(player1Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(player2Name);

        if (StringComparer.Ordinal.Equals(player1Id, player2Id))
            throw new ArgumentException("A player cannot be matched against themselves.");

        lock (syncRoot)
        {
            players.TryGetValue(player1Id, out var existingPlayer1);
            players.TryGetValue(player2Id, out var existingPlayer2);

            int rating1Before = existingPlayer1?.Rating ?? InitialRating;
            int rating2Before = existingPlayer2?.Rating ?? InitialRating;
            double expected1 = 1.0 / (
                1.0 + Math.Pow(
                    10.0,
                    ((double)rating2Before - rating1Before) / 400.0
                )
            );
            double score1 = player1Won ? 1.0 : 0.0;
            int rating1After = Math.Max(
                0,
                (int)Math.Round(
                    rating1Before + KFactor * (score1 - expected1),
                    MidpointRounding.AwayFromZero
                )
            );
            int rating2After = Math.Max(
                0,
                (int)Math.Round(
                    rating2Before + KFactor * ((1.0 - score1) - (1.0 - expected1)),
                    MidpointRounding.AwayFromZero
                )
            );

            var updatedPlayers = new Dictionary<string, StoredPlayer>(
                players,
                StringComparer.Ordinal
            )
            {
                [player1Id] = new StoredPlayer
                {
                    PlayerName = player1Name,
                    Rating = rating1After,
                    Wins = (existingPlayer1?.Wins ?? 0) + (player1Won ? 1 : 0),
                    Losses = (existingPlayer1?.Losses ?? 0) + (player1Won ? 0 : 1)
                },
                [player2Id] = new StoredPlayer
                {
                    PlayerName = player2Name,
                    Rating = rating2After,
                    Wins = (existingPlayer2?.Wins ?? 0) + (player1Won ? 0 : 1),
                    Losses = (existingPlayer2?.Losses ?? 0) + (player1Won ? 1 : 0)
                }
            };

            SavePlayers(updatedPlayers);
            players = updatedPlayers;

            return new EloMatchResult(
                rating1Before,
                rating1After,
                rating2Before,
                rating2After
            );
        }
    }

    private Dictionary<string, StoredPlayer> LoadPlayers() =>
        JsonStore.Load(
            dataFilePath,
            () => new Dictionary<string, StoredPlayer>(StringComparer.Ordinal),
            JsonOptions,
            ValidatePlayers
        );

    private static Dictionary<string, StoredPlayer> ValidatePlayers(
        Dictionary<string, StoredPlayer> storedPlayers
    )
    {
        var loadedPlayers = new Dictionary<string, StoredPlayer>(
            StringComparer.Ordinal
        );

        foreach (var entry in storedPlayers)
        {
            string playerId = ValidateSteamId(entry.Key, nameof(dataFilePath));
            StoredPlayer player = entry.Value;

            if (
                string.IsNullOrWhiteSpace(player.PlayerName) ||
                player.Rating < 0 ||
                player.Wins < 0 ||
                player.Losses < 0
            )
            {
                throw new InvalidDataException(
                    $"Ranked Elo data contains an invalid player record: {playerId}"
                );
            }

            loadedPlayers.Add(playerId, player);
        }

        return loadedPlayers;
    }

    private void SavePlayers(Dictionary<string, StoredPlayer> updatedPlayers) =>
        JsonStore.Save(dataFilePath, updatedPlayers, JsonOptions);

    private static string ValidateSteamId(string steamId64, string parameterName)
    {
        if (
            !ulong.TryParse(
                steamId64,
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out ulong parsedId
            ) ||
            parsedId == 0
        )
        {
            throw new ArgumentException(
                "A valid, non-zero SteamID64 is required.",
                parameterName
            );
        }

        return parsedId.ToString(CultureInfo.InvariantCulture);
    }

    private static RankedEloStats ToStats(
        string playerId,
        StoredPlayer player
    ) =>
        new(
            player.PlayerName,
            player.Rating,
            player.Wins,
            player.Losses,
            ulong.Parse(playerId, CultureInfo.InvariantCulture)
        );

    private sealed class StoredPlayer
    {
        public string PlayerName { get; set; } = string.Empty;
        public int Rating { get; set; }
        public int Wins { get; set; }
        public int Losses { get; set; }
    }
}

public sealed record RankedEloStats(
    string PlayerName,
    int Rating,
    int Wins,
    int Losses,
    ulong SteamId = 0
);

public sealed record EloMatchResult(
    int Player1RatingBefore,
    int Player1RatingAfter,
    int Player2RatingBefore,
    int Player2RatingAfter
);
