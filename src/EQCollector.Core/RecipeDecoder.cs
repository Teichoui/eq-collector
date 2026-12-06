using System.Buffers.Binary;
using System.Text;

namespace EQCollector.Core;

/// <summary>One ingredient line of a recipe, as the server's recipe-details reply lists it.</summary>
public sealed class RecipeComponent
{
    public uint ItemId { get; init; }
    public uint Icon { get; init; }
    public string Name { get; init; } = "";
    public int Count { get; set; }
}

/// <summary>One tradeskill recipe, built from a search/favourites reply (name, id, trivial) and, when the player opened it,
/// the details reply (ingredients).</summary>
public sealed class RecipeRecord
{
    public uint RecipeId { get; init; }
    public string? Name { get; init; }
    public uint Trivial { get; init; }
    public uint ComponentCount { get; init; }        // the server's own count, as sent in the search reply
    public uint ObjectType { get; init; }            // the kind of container the search was made at (0 = none)
    public uint SomeId { get; init; }                // the container's item id when it is a bag
    public List<RecipeComponent> Components { get; set; } = new();
    public double CapturedAt { get; set; }               // when the search reply was captured (epoch seconds)
    public double ComponentsCapturedAt { get; set; }     // when the ingredient list was captured
}

/// <summary>
/// Decodes the two packets the server sends for tradeskill recipes. The layouts are the ones EQEmu documents
/// (RecipeReply_Struct, SendTradeskillDetails in zone/tradeskills.cpp); whether the live servers still send exactly these
/// is confirmed against a real capture, never assumed -- see <see cref="RecipeFinder"/>, which only accepts a packet type
/// after several packets of it decode.
///
///   search / favourites reply, one packet per recipe, 84 bytes:
///       u32 object_type, u32 some_id, u32 component_count, u32 recipe_id, u32 trivial, char name[64]
///   details reply, one packet per recipe opened:
///       u32 recipe_id (big-endian), then (10 - n) words of 0xFFFFFFFF, then n ingredient entries, each
///       u32 item_id (big-endian), u32 icon (big-endian), zero-terminated name. An ingredient needed twice is listed twice.
/// </summary>
public static class RecipeDecoder
{
    public const int ReplySize = 84;
    private const int MaxDetailsEntries = 10;

    /// <summary>One recipe from a search or favourites reply. Throws <see cref="ParseException"/> when the bytes are not one.</summary>
    public static RecipeRecord DecodeReply(byte[] data)
    {
        // Exactly the documented 84 bytes (confirmed on live captures): a longer packet that merely starts like a reply is not one,
        // and one such packet is enough to make the finder trust its opcode.
        if (data.Length != ReplySize) throw new ParseException("reply size");
        var cur = new ByteCursor(data);
        uint objectType = cur.U32();
        uint someId = cur.U32();
        uint count = cur.U32();
        uint recipeId = cur.U32();
        uint trivial = cur.U32();
        if (objectType > 1000) throw new ParseException("object type");
        if (someId > int.MaxValue) throw new ParseException("container id");
        if (count > 100) throw new ParseException("component count");
        if (recipeId == 0 || recipeId > int.MaxValue) throw new ParseException("recipe id");
        if (trivial > 1500) throw new ParseException("trivial");
        string name = PrintableName(data, 20, 64, minLength: 3) ?? throw new ParseException("recipe name");
        return new RecipeRecord { RecipeId = recipeId, Name = name, Trivial = trivial, ComponentCount = count, ObjectType = objectType, SomeId = someId };
    }

    /// <summary>The ingredients of one recipe from a details reply. Throws <see cref="ParseException"/> when the bytes are not one.</summary>
    public static (uint RecipeId, List<RecipeComponent> Components) DecodeDetails(byte[] data)
    {
        if (data.Length < 4 + 4 + 8 + 2 || data.Length > 1024) throw new ParseException("details size");
        uint recipeId = BinaryPrimitives.ReadUInt32BigEndian(data);
        if (recipeId == 0 || recipeId > int.MaxValue) throw new ParseException("recipe id");

        // The unused ingredient slots come first. EQEmu fills them with 0xFFFFFFFF; the live client's server sends zero words
        // instead (confirmed on a 2026-11-26 capture: id, two zero words, then eight ingredients). Either is accepted, but one
        // reply uses one kind throughout, and an ingredient's item id is never 0, so there is no confusion with a real entry.
        int pos = 4;
        int empty = 0;
        uint? filler = null;
        while (empty < MaxDetailsEntries && pos + 4 <= data.Length)
        {
            uint word = BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(pos));
            if (word != 0xFFFFFFFF && word != 0) break;
            if (filler != null && word != filler) break;
            filler = word;
            empty++;
            pos += 4;
        }
        int entries = MaxDetailsEntries - empty;
        if (entries < 1) throw new ParseException("no ingredients");

        var components = new List<RecipeComponent>();
        for (int i = 0; i < entries; i++)
        {
            if (pos + 9 > data.Length) throw new ParseException("ran out of data");
            uint item = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos));
            uint icon = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos + 4));
            pos += 8;
            if (item == 0 || item > 2_000_000 || icon > 200_000) throw new ParseException("ingredient ids");
            string name = PrintableName(data, pos, 64, minLength: 1, out int used) ?? throw new ParseException("ingredient name");
            pos += used;

            var last = components.Count > 0 ? components[^1] : null;
            if (last != null && last.ItemId == item) last.Count++;            // "needs 2" is sent as the same entry twice
            else components.Add(new RecipeComponent { ItemId = item, Icon = icon, Name = name, Count = 1 });
        }
        // After the last ingredient the live server sends one more 4-byte field, 00 00 00 5F in all three replies of the
        // 2026-11-26 capture (meaning unknown; not an ingredient). It is allowed -- three zero bytes and one more -- and
        // otherwise only zero padding may follow, so a packet with other junk after its entries is still refused.
        int trailing = data.Length - pos;
        bool zeroPadding = data.AsSpan(pos).IndexOfAnyExcept((byte)0) < 0;
        bool fixedField = trailing == 4 && data[pos] == 0 && data[pos + 1] == 0 && data[pos + 2] == 0;
        if (!zeroPadding && !fixedField) throw new ParseException("trailing bytes");
        return (recipeId, components);
    }

    private static string? PrintableName(byte[] data, int offset, int maxLength, int minLength) => PrintableName(data, offset, maxLength, minLength, out _);

    /// <summary>A zero-terminated name of readable text starting at <paramref name="offset"/>; null when it is not one.
    /// <paramref name="used"/> is the number of bytes including the terminator.</summary>
    private static string? PrintableName(byte[] data, int offset, int maxLength, int minLength, out int used)
    {
        used = 0;
        int end = offset;
        int limit = Math.Min(data.Length, offset + maxLength);
        while (end < limit && data[end] != 0)
        {
            byte b = data[end];
            if (b < 32 || b == 127) return null;
            end++;
        }
        if (end >= limit || end - offset < minLength) return null;      // no terminator inside the field, or too short
        used = end - offset + 1;
        try
        {
            return new UTF8Encoding(false, true).GetString(data, offset, end - offset);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}

/// <summary>
/// Works out which application opcodes carry recipe search replies and recipe details, and decodes them. Opcodes change
/// with client patches, so each is learned from the traffic: a type is accepted only after several server packets of it
/// decode with a strict layout check (a reply needs three different recipes, a details packet two), which a random packet
/// is very unlikely to do. Packets seen before the type was known are decoded once it is.
/// </summary>
public sealed class RecipeFinder
{
    /// <summary>The search-reply and details-reply packet types seen on the live client build of 2026-11-26. A packet of
    /// one of these types that passes the same strict layout check is accepted at once, so a search that finds a single
    /// recipe is enough. Not trusted blindly: anything else still has to be learned from several packets, so a patch that
    /// moves the packet types costs nothing but the speed-up.</summary>
    public const ushort KnownReplyOpcode = 0x5977;
    public const ushort KnownDetailsOpcode = 0x5ec9;

    private const int NeedReplies = 3;
    private const int NeedDetails = 2;
    private const int MaxCandidates = 5000;
    private const int MaxRecipes = 200_000;

    private readonly Dictionary<ushort, List<(RecipeRecord Record, double Time)>> _replyCandidates = new();
    private readonly Dictionary<ushort, List<(uint Id, List<RecipeComponent> Parts, double Time)>> _detailCandidates = new();
    private readonly Dictionary<uint, RecipeRecord> _recipes = new();
    private readonly Dictionary<uint, List<RecipeComponent>> _orphanDetails = new();
    private readonly Dictionary<uint, double> _orphanTimes = new();                     // when each orphan ingredient list was captured     // ingredients of recipes whose search reply was not seen
    private ushort? _replyOpcode;
    private ushort? _detailsOpcode;
    private int _candidateCount;

    public ushort? ReplyOpcode => _replyOpcode;
    public ushort? DetailsOpcode => _detailsOpcode;

    /// <summary>How many details packets have been accepted. It moves when a recipe's ingredients are replaced, which no count of recipes shows.</summary>
    public int DetailsAccepted { get; private set; }
    public int Count => _recipes.Count;

    /// <summary>Recipes found, with their ingredients when those were seen too.</summary>
    public IEnumerable<RecipeRecord> Records => _recipes.Values.OrderBy(r => r.RecipeId);

    /// <summary>Ingredient lists seen for recipes whose name and trivial were not (no search reply came before).</summary>
    public IReadOnlyDictionary<uint, List<RecipeComponent>> OrphanDetails => _orphanDetails;

    /// <summary>When the ingredient list in <see cref="OrphanDetails"/> for a recipe was captured (epoch seconds).</summary>
    public double OrphanDetailTime(uint recipeId) => _orphanTimes.GetValueOrDefault(recipeId);

    /// <summary>Called for every application packet; returns the recipe it decoded (a reply, or one a details packet completed), or null.</summary>
    public RecipeRecord? OnPacket(AppPacket p)
    {
        if (p.ClientToServer) return null;

        if (_replyOpcode == null && p.Data.Length == RecipeDecoder.ReplySize)
        {
            try
            {
                var record = RecipeDecoder.DecodeReply(p.Data);
                record.CapturedAt = p.Timestamp;
                if (p.Opcode == KnownReplyOpcode)
                {
                    _replyOpcode = p.Opcode;
                    if (_replyCandidates.TryGetValue(p.Opcode, out var early)) foreach (var c in early) AddReply(c.Record);
                    ClearReplyCandidates();
                    return AddReply(record);
                }
                if (_candidateCount < MaxCandidates)
                {
                    if (!_replyCandidates.TryGetValue(p.Opcode, out var list)) _replyCandidates[p.Opcode] = list = new();
                    // One candidate per recipe: a repeat adds nothing towards the distinct-recipe threshold, and must not use up the budget.
                    if (!list.Any(c => c.Record.RecipeId == record.RecipeId))
                    {
                        list.Add((record, p.Timestamp));
                        _candidateCount++;
                    }
                    if (list.Select(c => c.Record.RecipeId).Distinct().Count() >= NeedReplies)
                    {
                        _replyOpcode = p.Opcode;
                        RecipeRecord? last = null;
                        foreach (var c in list) last = AddReply(c.Record);
                        ClearReplyCandidates();
                        return last;
                    }
                }
            }
            catch (ParseException)
            {
            }
        }
        else if (_replyOpcode != null && p.Opcode == _replyOpcode)
        {
            try
            {
                var record = RecipeDecoder.DecodeReply(p.Data);
                record.CapturedAt = p.Timestamp;
                return AddReply(record);
            }
            catch (ParseException)
            {
            }
            return null;
        }

        if (_detailsOpcode == null && p.Data.Length is >= 18 and <= 1024)
        {
            try
            {
                var (id, parts) = RecipeDecoder.DecodeDetails(p.Data);
                if (p.Opcode == KnownDetailsOpcode)
                {
                    _detailsOpcode = p.Opcode;
                    RecipeRecord? attached = null;
                    if (_detailCandidates.TryGetValue(p.Opcode, out var early)) foreach (var c in early) AddDetails(c.Id, c.Parts, c.Time);
                    ClearDetailCandidates();
                    attached = AddDetails(id, parts, p.Timestamp);
                    return attached;
                }
                if (_candidateCount < MaxCandidates)
                {
                    if (!_detailCandidates.TryGetValue(p.Opcode, out var list)) _detailCandidates[p.Opcode] = list = new();
                    if (!list.Any(c => c.Id == id))          // one candidate per recipe, as for replies
                    {
                        list.Add((id, parts, p.Timestamp));
                        _candidateCount++;
                    }
                    if (list.Select(c => c.Id).Distinct().Count() >= NeedDetails)
                    {
                        _detailsOpcode = p.Opcode;
                        RecipeRecord? last = null;
                        foreach (var c in list) last = AddDetails(c.Id, c.Parts, c.Time) ?? last;
                        ClearDetailCandidates();
                        return last;
                    }
                }
            }
            catch (ParseException)
            {
            }
        }
        else if (_detailsOpcode != null && p.Opcode == _detailsOpcode)
        {
            try
            {
                var (id, parts) = RecipeDecoder.DecodeDetails(p.Data);
                return AddDetails(id, parts, p.Timestamp);
            }
            catch (ParseException)
            {
            }
        }
        return null;
    }

    // Candidate lists are cleared once their type is accepted; the shared budget gets back what they held.
    private void ClearReplyCandidates()
    {
        _candidateCount -= _replyCandidates.Values.Sum(l => l.Count);
        _replyCandidates.Clear();
    }

    private void ClearDetailCandidates()
    {
        _candidateCount -= _detailCandidates.Values.Sum(l => l.Count);
        _detailCandidates.Clear();
    }

    private RecipeRecord? AddReply(RecipeRecord record)
    {
        if (_recipes.Count >= MaxRecipes && !_recipes.ContainsKey(record.RecipeId)) return null;
        if (_recipes.TryGetValue(record.RecipeId, out var old))      // keep the ingredients already seen, and when they were
        {
            record.Components = old.Components;
            record.ComponentsCapturedAt = old.ComponentsCapturedAt;
        }
        else if (_orphanDetails.Remove(record.RecipeId, out var parts))
        {
            record.Components = parts;
            record.ComponentsCapturedAt = _orphanTimes.Remove(record.RecipeId, out var at) ? at : 0;
        }
        _recipes[record.RecipeId] = record;
        return record;
    }

    private RecipeRecord? AddDetails(uint id, List<RecipeComponent> parts, double time)
    {
        DetailsAccepted++;
        if (_recipes.TryGetValue(id, out var record))
        {
            record.Components = parts;
            record.ComponentsCapturedAt = time;
            return record;
        }
        if (_orphanDetails.Count < MaxRecipes || _orphanDetails.ContainsKey(id))
        {
            _orphanDetails[id] = parts;
            _orphanTimes[id] = time;
        }
        return null;
    }
}
