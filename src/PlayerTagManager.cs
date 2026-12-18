using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Text.Json;

using DeadworksManaged.Api;

namespace aimLOCK;

public enum PlayerTag
{
    YouTube,
    Twitch,
    Owner,
    Staff,
    Aimlock,
    Supporter,
    GuildTag,
    Rank
}

public sealed class PlayerTagManager
{
    private const int PawnRetries = 8;
    private const float TagHeight = 100f;
    private const float FontSize = 64f;
    private const float WorldUnitsPerPx = 0.2f;
    private const float TagBackgroundPadding = 8f;
    private const float RankTagExtraBackgroundPadding = FontSize * WorldUnitsPerPx;
    private const int TagBackgroundRows = 1;
    private const byte TagBackgroundAlpha = 160;
    private const char TagBackgroundGlyph = '\u2588';
    // Stands the text upright; billboard mode then only turns it around the up axis.
    private static readonly Vector3 UprightTextAngles = new(180f, 90f, 270f);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true
    };

    private readonly aimLOCK server;
    public const string TagsFileName = "player-tags.json";
    public const string StableTagsFileName = "player-tags-by-id.json";
    public const string GrantedTagsFileName = "player-tag-grants.json";
    public const string VisibilityFileName = "player-tag-visibility.json";
    public const string StableVisibilityFileName = "player-tag-visibility-by-id.json";
    private readonly string tagsFilePath = JsonStore.PathFor(TagsFileName);
    private readonly string stableTagsFilePath = JsonStore.PathFor(StableTagsFileName);
    private readonly string grantedTagsFilePath = JsonStore.PathFor(GrantedTagsFileName);
    private readonly string visibilityFilePath = JsonStore.PathFor(VisibilityFileName);
    private readonly string stableVisibilityFilePath =
        JsonStore.PathFor(StableVisibilityFileName);
    public const string ClearedTagsFileName = "player-tag-cleared-by-id.json";
    private readonly string clearedTagsFilePath = JsonStore.PathFor(ClearedTagsFileName);
    // Best first: the tag a player gets automatically when they have not chosen one.
    private static readonly PlayerTag[] TagPriority =
    {
        PlayerTag.Owner,
        PlayerTag.Staff,
        PlayerTag.Aimlock,
        PlayerTag.YouTube,
        PlayerTag.Twitch,
        PlayerTag.Supporter,
        PlayerTag.GuildTag,
        PlayerTag.Rank,
    };
    private readonly Dictionary<string, PlayerTag> tags =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<ulong, PlayerTag> stableTags = new();
    private readonly Dictionary<ulong, HashSet<PlayerTag>> grantedTags = new();
    private readonly Dictionary<ulong, List<CPointWorldText>> activeTags = new();
    private readonly Dictionary<ulong, CPointWorldText> activeTagBackgrounds = new();
    private readonly Dictionary<ulong, PlayerTag> activeTagValues = new();
    private readonly Dictionary<ulong, string> activeTagDisplayTexts = new();
    private readonly Dictionary<ulong, uint> activeTagPawnHandles = new();
    private readonly Dictionary<ulong, int> refreshVersions = new();
    private readonly HashSet<string> hiddenTags =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<ulong> hiddenSteamIds = new();
    // Players who removed their tag on purpose; they are not given one automatically.
    private readonly HashSet<ulong> clearedSteamIds = new();

    public PlayerTagManager(aimLOCK server)
    {
        this.server = server;
        LoadTags();
        LoadHiddenTags();
        LoadStableTags();
        LoadGrantedTags();
        LoadHiddenSteamIds();
        LoadClearedSteamIds();
    }

    public void Initialize()
    {
        MigrateNameKeyedTags();

        foreach (var player in Players.GetAll())
            RefreshPlayerTag(player);
    }

    public void SetTag(ulong steamId, PlayerTag tag)
    {
        var updatedStableTags = new Dictionary<ulong, PlayerTag>(stableTags)
        {
            [steamId] = tag
        };

        SaveStableTags(updatedStableTags);
        ReplaceStableTags(updatedStableTags);
        SetTagCleared(steamId, false);
        RefreshOnlinePlayer(steamId);
    }

    /* A deliberate removal: the player is not given a tag automatically afterwards */
    public void ClearTag(ulong steamId)
    {
        RemoveTag(steamId);
        SetTagCleared(steamId, true);
    }

    public bool RemoveTag(ulong steamId)
    {
        var updatedStableTags = new Dictionary<ulong, PlayerTag>(stableTags);
        if (!updatedStableTags.Remove(steamId))
            return false;

        SaveStableTags(updatedStableTags);
        ReplaceStableTags(updatedStableTags);
        RefreshOnlinePlayer(steamId);
        return true;
    }

    public void GrantTag(ulong steamId, PlayerTag tag)
    {
        var updatedGrants = grantedTags.ToDictionary(
            entry => entry.Key,
            entry => new HashSet<PlayerTag>(entry.Value)
        );
        if (!updatedGrants.TryGetValue(steamId, out var playerTags))
        {
            playerTags = new HashSet<PlayerTag>();
            updatedGrants[steamId] = playerTags;
        }

        playerTags.Add(tag);
        SaveGrantedTags(updatedGrants);
        ReplaceGrantedTags(updatedGrants);
    }

    public bool RevokeTag(ulong steamId, PlayerTag tag)
    {
        var updatedGrants = grantedTags.ToDictionary(
            entry => entry.Key,
            entry => new HashSet<PlayerTag>(entry.Value)
        );
        if (
            !updatedGrants.TryGetValue(steamId, out var playerTags) ||
            !playerTags.Remove(tag)
        )
        {
            return false;
        }

        if (playerTags.Count == 0)
            updatedGrants.Remove(steamId);

        SaveGrantedTags(updatedGrants);
        ReplaceGrantedTags(updatedGrants);

        if (
            stableTags.TryGetValue(steamId, out PlayerTag equippedTag) &&
            equippedTag == tag
        )
        {
            RemoveTag(steamId);
            TryAutoEquipBestTag(steamId);
        }

        return true;
    }

    /* Tags the player may wear, best first */
    public PlayerTag[] GetUsableTags(ulong steamId)
    {
        bool inGuild = server.GuildManager.GetMemberTag(steamId) != null;
        return TagPriority
            .Where(tag =>
                tag == PlayerTag.GuildTag ? inGuild : CanUseTag(steamId, tag)
            )
            .ToArray();
    }

    public bool IsWearing(ulong steamId, PlayerTag tag) =>
        stableTags.TryGetValue(steamId, out PlayerTag equippedTag) && equippedTag == tag;

    /* Gives the best usable tag to a player who has none and never removed theirs */
    public bool TryAutoEquipBestTag(ulong steamId)
    {
        if (stableTags.ContainsKey(steamId) || clearedSteamIds.Contains(steamId))
            return false;

        PlayerTag[] usableTags = GetUsableTags(steamId)
            .Where(tag => tag != PlayerTag.Rank)
            .ToArray();
        if (usableTags.Length == 0)
            return false;

        try
        {
            SetTag(steamId, usableTags[0]);
            return true;
        }
        catch (IOException ex)
        {
            Console.WriteLine($"Failed to auto-equip a tag for {steamId}: {ex}");
        }
        catch (UnauthorizedAccessException ex)
        {
            Console.WriteLine($"Failed to auto-equip a tag for {steamId}: {ex}");
        }

        return false;
    }

    /* Join hint, only for players wearing a visible tag who have others to choose from */
    public string? GetTagHint(ulong steamId)
    {
        if (
            hiddenSteamIds.Contains(steamId) ||
            !stableTags.TryGetValue(steamId, out PlayerTag equippedTag)
        )
        {
            return null;
        }

        string[] otherTags = GetUsableTags(steamId)
            .Where(tag => tag != equippedTag)
            .Select(GetTagToken)
            .ToArray();
        if (otherTags.Length == 0)
            return null;

        return
            $"[aimLOCK] Your overhead tag is {GetTagToken(equippedTag)}. " +
            $"You also have: {string.Join(", ", otherTags)}. Change it with /tag <name>.";
    }


    // Guild members can always wear their own guild's tag; every other tag is granted.
    public bool CanUseTag(ulong steamId, PlayerTag tag) =>
        tag == PlayerTag.Rank ||
        (tag == PlayerTag.GuildTag &&
            server.GuildManager.GetMemberTag(steamId) != null) ||
        (grantedTags.TryGetValue(steamId, out var playerTags) &&
            playerTags.Contains(tag));

    public string FormatPlayerNameWithSelectedTag(
        ulong steamId,
        string playerName,
        string? guildTag
    )
    {
        if (!stableTags.TryGetValue(steamId, out PlayerTag tag))
            return playerName;
        if (tag == PlayerTag.GuildTag)
            return string.IsNullOrWhiteSpace(guildTag)
                ? playerName
                : $"[{guildTag}] {playerName}";
        if (tag == PlayerTag.Rank)
        {
            int rating = server.RankedElo.GetStats(
                steamId.ToString(
                    System.Globalization.CultureInfo.InvariantCulture
                ),
                playerName
            ).Rating;
            return $"{RankedEloManager.GetRankTag(rating).Text} {playerName}";
        }

        string overheadTag = tag switch
        {
            PlayerTag.YouTube => "[YT]",
            PlayerTag.Twitch => "[TTV]",
            PlayerTag.Owner => "[OWNER]",
            PlayerTag.Staff => "[STAFF]",
            PlayerTag.Aimlock => "[aimlock.xyz]",
            PlayerTag.Supporter => "[♥]",
            PlayerTag.Rank => throw new InvalidOperationException(
                "Rank tags are formatted using the player's current Elo."
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(tag))
        };
        return $"{overheadTag} {playerName}";
    }

    public string GetGrantedTagList(ulong steamId)
    {
        var usableTags = grantedTags.TryGetValue(steamId, out var playerTags)
            ? new HashSet<PlayerTag>(playerTags)
            : new HashSet<PlayerTag>();
        usableTags.Add(PlayerTag.Rank);
        if (server.GuildManager.GetMemberTag(steamId) != null)
            usableTags.Add(PlayerTag.GuildTag);
        else
            usableTags.Remove(PlayerTag.GuildTag);

        if (usableTags.Count == 0)
            return "No overhead tags have been granted to you yet.";

        string[] names = usableTags
            .Select(GetTagToken)
            .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        return "Tags you can use: " + string.Join(", ", names) + ".";
    }

    public void RefreshGuildTags()
    {
        foreach (var player in Players.GetAll())
        {
            // A player with no tag who just joined a guild gets the guild tag.
            if (!player.IsBot)
                TryAutoEquipBestTag(player.PlayerSteamId);
            RefreshPlayerTag(player);
        }
    }

    public void RefreshPlayerTag(CCitadelPlayerController player)
    {
        ulong steamId = player.PlayerSteamId;
        int version = refreshVersions.TryGetValue(steamId, out int currentVersion)
            ? currentVersion + 1
            : 1;
        refreshVersions[steamId] = version;
        RefreshPlayerTag(player, version, PawnRetries);
    }

    public void SetTagVisibility(CCitadelPlayerController player, bool visible)
    {
        var updatedHiddenSteamIds = new HashSet<ulong>(hiddenSteamIds);

        if (visible)
            updatedHiddenSteamIds.Remove(player.PlayerSteamId);
        else
            updatedHiddenSteamIds.Add(player.PlayerSteamId);

        SaveHiddenSteamIds(updatedHiddenSteamIds);
        hiddenSteamIds.Clear();
        foreach (ulong hiddenSteamId in updatedHiddenSteamIds)
            hiddenSteamIds.Add(hiddenSteamId);
        RefreshPlayerTag(player);
    }

    private void RefreshPlayerTag(
        CCitadelPlayerController player,
        int version,
        int retriesRemaining)
    {
        if (!player.IsValid)
            return;

        ulong steamId = player.PlayerSteamId;
        var pawn = player.GetHeroPawn();
        if (pawn == null || !pawn.IsValid)
        {
            RemoveTagEntity(steamId);
            if (retriesRemaining > 0)
                ScheduleTagRetry(player, steamId, version, retriesRemaining - 1);
            return;
        }

        if (hiddenSteamIds.Contains(steamId))
        {
            RemoveTagEntity(steamId);
            return;
        }

        if (
            stableTags.TryGetValue(steamId, out PlayerTag tag) &&
            GetTagStyle(tag, steamId, player.PlayerName) is { } style
        )
        {
            if (!HasCurrentTagEntities(steamId, tag, pawn, style.Text))
            {
                RemoveTagEntity(steamId);
                CreateTagEntities(steamId, player.PlayerName, pawn, tag, style);
            }
        }
        else
        {
            RemoveTagEntity(steamId);
        }
    }

    /* The hero pawn is not ready yet: try again unless a newer refresh started */
    private void ScheduleTagRetry(
        CCitadelPlayerController player,
        ulong steamId,
        int version,
        int retriesRemaining
    )
    {
        server.ScheduleOnce(0.5.Seconds(), () =>
        {
            if (
                refreshVersions.TryGetValue(steamId, out int activeVersion) &&
                activeVersion == version
            )
            {
                RefreshPlayerTag(player, version, retriesRemaining);
            }
        });
    }

    /* The same tag on the same pawn keeps its entities; guild tags are always rebuilt */
    private bool HasCurrentTagEntities(
        ulong steamId,
        PlayerTag tag,
        CCitadelPlayerPawn pawn,
        string displayText
    ) =>
        tag != PlayerTag.GuildTag &&
        activeTagValues.TryGetValue(steamId, out PlayerTag activeTag) &&
        activeTag == tag &&
        activeTagDisplayTexts.TryGetValue(steamId, out string? activeDisplayText) &&
        activeDisplayText == displayText &&
        activeTagPawnHandles.TryGetValue(steamId, out uint activePawnHandle) &&
        activePawnHandle == pawn.EntityHandle &&
        activeTagBackgrounds.TryGetValue(steamId, out var background) &&
        background.IsValid &&
        activeTags.TryGetValue(steamId, out var texts) &&
        texts.Count > 0 &&
        texts.All(text => text.IsValid);

    private void CreateTagEntities(
        ulong steamId,
        string playerName,
        CCitadelPlayerPawn pawn,
        PlayerTag tag,
        TagStyle style
    )
    {
        var background = CreateOverheadText(
            pawn,
            BuildBackgroundRow(style.Text, tag == PlayerTag.Rank),
            (uint)TagBackgroundAlpha << 24
        );
        if (background == null)
        {
            Console.WriteLine(
                $"[aimLOCK] Failed to create the background for {playerName}'s overhead tag."
            );
            return;
        }

        background.Fullbright = true;
        background.DepthOffset = -1f;

        var text = CreateOverheadText(
            pawn,
            style.Text,
            GetTagTextColor(style)
        );
        if (text == null)
        {
            background.Remove();
            Console.WriteLine(
                $"[aimLOCK] Failed to create the overhead tag for {playerName}."
            );
            return;
        }

        activeTags[steamId] = new List<CPointWorldText> { text };
        activeTagBackgrounds[steamId] = background;
        activeTagValues[steamId] = tag;
        activeTagDisplayTexts[steamId] = style.Text;
        activeTagPawnHandles[steamId] = pawn.EntityHandle;
    }

    /* Text above the pawn's head: it follows the pawn and turns to face every viewer */
    private static CPointWorldText? CreateOverheadText(
        CCitadelPlayerPawn pawn,
        string text,
        uint color,
        float height = TagHeight,
        float horizontalOffset = 0f
    )
    {
        Vector3 headPosition = pawn.Position +
            new Vector3(0f, horizontalOffset, height);
        var entity = CPointWorldText.Create(
            text,
            headPosition,
            fontSize: FontSize,
            worldUnitsPerPx: WorldUnitsPerPx,
            fontName: "RetailDemo-Bold",
            reorientMode: 1
        );
        if (entity == null)
            return null;

        entity.ColorABGR = color;
        entity.JustifyHorizontal = HorizontalJustify.Center;
        entity.SetParent(pawn);
        entity.Teleport(
            position: headPosition,
            angles: UprightTextAngles
        );
        return entity;
    }

    private static uint GetTagTextColor(TagStyle style) =>
        style.ColorStopCount switch
        {
            <= 1 => style.Color,
            2 => InterpolateAbgr(style.Color, style.EndColor, 0.5f),
            _ => style.MiddleColor
        };

    private static uint InterpolateAbgr(uint start, uint end, float amount)
    {
        static uint BlendChannel(uint startChannel, uint endChannel, float t) =>
            (uint)Math.Round(startChannel + (endChannel - (double)startChannel) * t);

        uint alpha = BlendChannel(start >> 24, end >> 24, amount);
        uint blue = BlendChannel((start >> 16) & 0xFF, (end >> 16) & 0xFF, amount);
        uint green = BlendChannel((start >> 8) & 0xFF, (end >> 8) & 0xFF, amount);
        uint red = BlendChannel(start & 0xFF, end & 0xFF, amount);
        return alpha << 24 | blue << 16 | green << 8 | red;
    }

    /* A row of block glyphs wide enough to sit behind the tag text */
    private static string BuildBackgroundRow(string tagText, bool isRankTag)
    {
        // 0.41 is the average character width of the font relative to its size.
        float textWidth = tagText.Length * FontSize * WorldUnitsPerPx * 0.41f;
        float glyphWidth = FontSize * WorldUnitsPerPx;
        float padding = TagBackgroundPadding +
            (isRankTag ? RankTagExtraBackgroundPadding : 0f);
        int glyphCount = Math.Max(
            1,
            (int)Math.Ceiling((textWidth + padding * 2f) / glyphWidth)
        );
        string row = new(TagBackgroundGlyph, glyphCount);
        return string.Join("\n", Enumerable.Repeat(row, TagBackgroundRows));
    }

    public static bool TryParseTag(string tagName, out PlayerTag tag)
    {
        tag = tagName.Trim().ToUpperInvariant() switch
        {
            "YT" => PlayerTag.YouTube,
            "TTV" => PlayerTag.Twitch,
            "OWNER" => PlayerTag.Owner,
            "STAFF" => PlayerTag.Staff,
            "AIMLOCK" => PlayerTag.Aimlock,
            "SUPPORTER" => PlayerTag.Supporter,
            "GUILD" or "GUILDTAG" => PlayerTag.GuildTag,
            "RANK" => PlayerTag.Rank,
            _ => (PlayerTag)(-1)
        };
        return Enum.IsDefined(typeof(PlayerTag), tag);
    }

    public static string GetTagToken(PlayerTag tag) =>
        tag switch
        {
            PlayerTag.YouTube => "YT",
            PlayerTag.Twitch => "TTV",
            PlayerTag.Owner => "OWNER",
            PlayerTag.Staff => "STAFF",
            PlayerTag.Aimlock => "AIMLOCK",
            PlayerTag.Supporter => "SUPPORTER",
            PlayerTag.GuildTag => "GUILDTAG",
            PlayerTag.Rank => "RANK",
            _ => throw new ArgumentOutOfRangeException(nameof(tag))
        };

    private TagStyle? GetTagStyle(
        PlayerTag tag,
        ulong steamId,
        string playerName
    )
    {
        if (tag == PlayerTag.GuildTag)
        {
            string? guildTag = server.GuildManager.GetMemberTag(steamId);
            return string.IsNullOrWhiteSpace(guildTag)
                ? null
                : new TagStyle($"[{guildTag}]", 0xFFFFFFFF);
        }

        // Colors are ABGR.
        return tag switch
        {
            PlayerTag.YouTube => new TagStyle("[YT]", 0xFF0000FF),
            PlayerTag.Twitch => new TagStyle("[TTV]", 0xFFF755A8),
            PlayerTag.Owner => new TagStyle("[OWNER]", 0xFF00D7FF),
            PlayerTag.Staff => new TagStyle("[STAFF]", 0xFF00FFFF),
            PlayerTag.Aimlock => new TagStyle("[aimlock.xyz]", 0xFFFFFFFF),
            PlayerTag.Supporter => new TagStyle("[♥]", 0xFFB469FF),
            PlayerTag.Rank => GetRankTagStyle(steamId, playerName),
            _ => throw new ArgumentOutOfRangeException(nameof(tag))
        };
    }

    private TagStyle GetRankTagStyle(ulong steamId, string playerName)
    {
        int rating = server.RankedElo.GetStats(
            steamId.ToString(
                System.Globalization.CultureInfo.InvariantCulture
            ),
            playerName
        ).Rating;
        var rank = RankedEloManager.GetRankTag(rating);
        return new TagStyle(
            rank.Text,
            rank.StartColorABGR,
            rank.MiddleColorABGR,
            rank.EndColorABGR,
            rank.ColorStopCount
        );
    }

    private void RefreshOnlinePlayer(ulong steamId)
    {
        foreach (var player in Players.GetAll())
        {
            if (player.PlayerSteamId == steamId)
                RefreshPlayerTag(player);
        }
    }

    private ulong[] ResolveLegacyName(
        string playerName,
        IEnumerable<CCitadelPlayerController> onlinePlayers
    ) =>
        onlinePlayers
            .Where(player => !player.IsBot && string.Equals(
                player.PlayerName?.Trim(),
                playerName,
                StringComparison.OrdinalIgnoreCase
            ))
            .Select(player => player.PlayerSteamId)
            .Concat(server.PlayerRecords.Values
                .Where(record =>
                    !string.IsNullOrWhiteSpace(record.LastKnownName) &&
                    string.Equals(
                        record.LastKnownName.Trim(),
                        playerName,
                        StringComparison.OrdinalIgnoreCase
                    )
                )
                .Select(record => record.SteamId))
            .Where(steamId => steamId != 0)
            .Distinct()
            .ToArray();

    /* Name-keyed tag migration */

    private void MigrateNameKeyedTags()
    {
        if (tags.Count == 0 && hiddenTags.Count == 0)
            return;

        var onlinePlayers = Players.GetAll().ToArray();
        var updatedStableTags = new Dictionary<ulong, PlayerTag>(stableTags);
        var updatedHiddenSteamIds = new HashSet<ulong>(hiddenSteamIds);

        foreach (var entry in tags)
        {
            ulong[] steamIds = ResolveLegacyName(entry.Key, onlinePlayers);
            if (steamIds.Length != 1)
            {
                Console.WriteLine(
                    $"Failed to migrate the {GetTagToken(entry.Value)} tag for \"{entry.Key}\": " +
                    $"{steamIds.Length} players match that name. Set it again with /tag."
                );
                continue;
            }

            updatedStableTags.TryAdd(steamIds[0], entry.Value);
        }

        foreach (string playerName in hiddenTags)
        {
            ulong[] steamIds = ResolveLegacyName(playerName, onlinePlayers);
            if (steamIds.Length == 1)
                updatedHiddenSteamIds.Add(steamIds[0]);
        }

        try
        {
            BackUpLegacyFile(tagsFilePath);
            BackUpLegacyFile(visibilityFilePath);
            SaveStableTags(updatedStableTags);
            SaveHiddenSteamIds(updatedHiddenSteamIds);
            SaveTags(new Dictionary<string, PlayerTag>());
            SaveHiddenTags(new HashSet<string>());
        }
        catch (IOException ex)
        {
            Console.WriteLine($"Failed to migrate name-keyed player tags: {ex}");
            return;
        }
        catch (UnauthorizedAccessException ex)
        {
            Console.WriteLine($"Access denied migrating name-keyed player tags: {ex}");
            return;
        }

        ReplaceStableTags(updatedStableTags);
        hiddenSteamIds.Clear();
        foreach (ulong steamId in updatedHiddenSteamIds)
            hiddenSteamIds.Add(steamId);
        tags.Clear();
        hiddenTags.Clear();

        Console.WriteLine("[aimLOCK] Overhead tags are now saved by SteamID. Current holders:");
        foreach (var entry in stableTags)
        {
            string name = server.PlayerRecords.TryGetValue(entry.Key, out var record)
                ? record.LastKnownName
                : "unknown";
            Console.WriteLine(
                $"[aimLOCK]   {entry.Key} ({name}): {GetTagToken(entry.Value)}"
            );
        }
    }

    private static void BackUpLegacyFile(string path)
    {
        if (!File.Exists(path))
            return;

        File.Copy(
            path,
            $"{path}.migrated-{DateTime.UtcNow:yyyyMMdd-HHmmss}",
            overwrite: false
        );
    }

    private void RemoveTagEntity(ulong steamId)
    {
        if (
            activeTagBackgrounds.Remove(steamId, out var backgroundText) &&
            backgroundText.IsValid
        )
        {
            backgroundText.Remove();
        }

        if (activeTags.Remove(steamId, out var texts))
        {
            foreach (var text in texts)
            {
                if (text.IsValid)
                    text.Remove();
            }
        }

        activeTagValues.Remove(steamId);
        activeTagDisplayTexts.Remove(steamId);
        activeTagPawnHandles.Remove(steamId);
    }

    /* On unload: a reloaded plugin starts without knowing these entities */
    public void RemoveAllTagEntities()
    {
        ulong[] steamIds = activeTags.Keys
            .Concat(activeTagBackgrounds.Keys)
            .Distinct()
            .ToArray();
        foreach (ulong steamId in steamIds)
            RemoveTagEntity(steamId);
    }

    private readonly record struct TagStyle(
        string Text,
        uint Color,
        uint MiddleColor,
        uint EndColor,
        int ColorStopCount
    )
    {
        public TagStyle(string text, uint color)
            : this(text, color, color, color, 1)
        {
        }
    }

    private void ReplaceStableTags(Dictionary<ulong, PlayerTag> updatedTags)
    {
        stableTags.Clear();
        foreach (var entry in updatedTags)
            stableTags[entry.Key] = entry.Value;
    }

    private void ReplaceGrantedTags(
        Dictionary<ulong, HashSet<PlayerTag>> updatedGrants
    )
    {
        grantedTags.Clear();
        foreach (var entry in updatedGrants)
            grantedTags[entry.Key] = entry.Value;
    }

    private static string NormalizePlayerName(string playerName)
    {
        if (string.IsNullOrWhiteSpace(playerName))
            throw new ArgumentException("A player name is required.", nameof(playerName));

        return playerName.Trim();
    }

    private void LoadTags()
    {
        var loaded = JsonStore.Load(
            tagsFilePath,
            () => new Dictionary<string, PlayerTag>(),
            JsonOptions
        );
        foreach (var entry in loaded)
        {
            if (Enum.IsDefined(typeof(PlayerTag), entry.Value))
                tags[NormalizePlayerName(entry.Key)] = entry.Value;
        }
    }

    private void LoadHiddenTags()
    {
        var loaded = JsonStore.Load(
            visibilityFilePath,
            () => new HashSet<string>(),
            JsonOptions
        );
        foreach (string playerName in loaded)
        {
            if (!string.IsNullOrWhiteSpace(playerName))
                hiddenTags.Add(NormalizePlayerName(playerName));
        }
    }

    private void LoadStableTags()
    {
        var loaded = JsonStore.Load(
            stableTagsFilePath,
            () => new Dictionary<ulong, PlayerTag>(),
            JsonOptions
        );
        foreach (var entry in loaded)
        {
            if (Enum.IsDefined(typeof(PlayerTag), entry.Value))
                stableTags[entry.Key] = entry.Value;
        }
    }

    private void LoadGrantedTags()
    {
        var loaded = JsonStore.Load(
            grantedTagsFilePath,
            () => new Dictionary<ulong, HashSet<PlayerTag>>(),
            JsonOptions
        );
        foreach (var entry in loaded)
        {
            if (entry.Key == 0 || entry.Key == ulong.MaxValue || entry.Value == null)
                continue;

            PlayerTag[] validTags = entry.Value
                .Where(tag => Enum.IsDefined(typeof(PlayerTag), tag))
                .Distinct()
                .ToArray();
            if (validTags.Length > 0)
                grantedTags[entry.Key] = new HashSet<PlayerTag>(validTags);
        }
    }

    private void LoadHiddenSteamIds()
    {
        var loaded = JsonStore.Load(
            stableVisibilityFilePath,
            () => new HashSet<ulong>(),
            JsonOptions
        );
        foreach (ulong steamId in loaded)
            hiddenSteamIds.Add(steamId);
    }

    private void LoadClearedSteamIds()
    {
        var loaded = JsonStore.Load(
            clearedTagsFilePath,
            () => new HashSet<ulong>(),
            JsonOptions
        );
        foreach (ulong steamId in loaded)
            clearedSteamIds.Add(steamId);
    }

    private void SetTagCleared(ulong steamId, bool cleared)
    {
        if (clearedSteamIds.Contains(steamId) == cleared)
            return;

        var updatedClearedSteamIds = new HashSet<ulong>(clearedSteamIds);
        if (cleared)
            updatedClearedSteamIds.Add(steamId);
        else
            updatedClearedSteamIds.Remove(steamId);

        JsonStore.Save(
            clearedTagsFilePath,
            updatedClearedSteamIds,
            JsonOptions,
            durable: false
        );
        if (cleared)
            clearedSteamIds.Add(steamId);
        else
            clearedSteamIds.Remove(steamId);
    }

    private void SaveHiddenTags(HashSet<string> hiddenTagsToSave) =>
        JsonStore.Save(
            visibilityFilePath,
            hiddenTagsToSave,
            JsonOptions,
            durable: false
        );

    private void SaveHiddenSteamIds(HashSet<ulong> hiddenSteamIdsToSave) =>
        JsonStore.Save(
            stableVisibilityFilePath,
            hiddenSteamIdsToSave,
            JsonOptions,
            durable: false
        );

    private void SaveTags(Dictionary<string, PlayerTag> tagsToSave) =>
        JsonStore.Save(
            tagsFilePath,
            tagsToSave,
            JsonOptions,
            durable: false
        );

    private void SaveStableTags(Dictionary<ulong, PlayerTag> tagsToSave) =>
        JsonStore.Save(
            stableTagsFilePath,
            tagsToSave,
            JsonOptions,
            durable: false
        );

    private void SaveGrantedTags(
        Dictionary<ulong, HashSet<PlayerTag>> grantsToSave
    ) =>
        JsonStore.Save(
            grantedTagsFilePath,
            grantsToSave,
            JsonOptions,
            durable: false
        );
}
