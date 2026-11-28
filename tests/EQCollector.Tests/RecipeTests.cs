using System.Buffers.Binary;
using System.Text;
using EQCollector.Core;
using Xunit;

namespace EQCollector.Tests;

/// <summary>The recipe decoders and the finder that learns their packet types, on synthetic packets built the way EQEmu's
/// RecipeReply_Struct and SendTradeskillDetails lay them out.</summary>
public class RecipeTests
{
    private static byte[] Reply(uint recipeId, string name, uint trivial = 100, uint count = 3, uint objectType = 0, uint someId = 0)
    {
        var d = new byte[84];
        BitConverter.GetBytes(objectType).CopyTo(d, 0);
        BitConverter.GetBytes(someId).CopyTo(d, 4);
        BitConverter.GetBytes(count).CopyTo(d, 8);
        BitConverter.GetBytes(recipeId).CopyTo(d, 12);
        BitConverter.GetBytes(trivial).CopyTo(d, 16);
        Encoding.UTF8.GetBytes(name).CopyTo(d, 20);
        return d;
    }

    private static byte[] Details(uint recipeId, params (uint Item, uint Icon, string Name)[] entries)
    {
        var ms = new MemoryStream();
        var big = new byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(big, recipeId);
        ms.Write(big);
        for (int i = entries.Length; i < 10; i++) ms.Write(new byte[] { 0xFF, 0xFF, 0xFF, 0xFF });
        foreach (var (item, icon, name) in entries)
        {
            BinaryPrimitives.WriteUInt32BigEndian(big, item);
            ms.Write(big);
            BinaryPrimitives.WriteUInt32BigEndian(big, icon);
            ms.Write(big);
            ms.Write(Encoding.UTF8.GetBytes(name));
            ms.WriteByte(0);
        }
        return ms.ToArray();
    }

    private static AppPacket Pkt(ushort opcode, byte[] data, bool clientToServer = false, double time = 1) => new(opcode, data, time, clientToServer, 50000);

    [Fact]
    public void A_search_reply_decodes()
    {
        var r = RecipeDecoder.DecodeReply(Reply(66307, "Riven Arcana Powder", trivial: 135, count: 4, objectType: 5, someId: 0));
        Assert.Equal(66307u, r.RecipeId);
        Assert.Equal("Riven Arcana Powder", r.Name);
        Assert.Equal(135u, r.Trivial);
        Assert.Equal(4u, r.ComponentCount);
        Assert.Equal(5u, r.ObjectType);
    }

    [Theory]
    [InlineData(0)]          // recipe id 0
    [InlineData(1)]          // trivial far too large
    [InlineData(2)]          // object type far too large
    [InlineData(3)]          // name too short
    [InlineData(4)]          // name has a control character
    [InlineData(5)]          // name is not terminated inside its 64 bytes
    public void A_bad_search_reply_is_rejected(int which)
    {
        var d = Reply(1000, "Fine Steel Short Sword");
        switch (which)
        {
            case 0: BitConverter.GetBytes(0u).CopyTo(d, 12); break;
            case 1: BitConverter.GetBytes(60000u).CopyTo(d, 16); break;
            case 2: BitConverter.GetBytes(70000u).CopyTo(d, 0); break;
            case 3: d[22] = 0; break;
            case 4: d[25] = 7; break;
            case 5: for (int i = 20; i < 84; i++) d[i] = (byte)'A'; break;
        }
        Assert.Throws<ParseException>(() => RecipeDecoder.DecodeReply(d));
    }

    [Fact]
    public void Details_decode_with_repeats_counted_as_a_quantity()
    {
        var (id, parts) = RecipeDecoder.DecodeDetails(Details(66307, (10001, 500, "Riven Ore"), (10001, 500, "Riven Ore"), (20002, 600, "Flux")));
        Assert.Equal(66307u, id);
        Assert.Equal(2, parts.Count);
        Assert.Equal("Riven Ore", parts[0].Name);
        Assert.Equal(2, parts[0].Count);
        Assert.Equal(20002u, parts[1].ItemId);
        Assert.Equal(1, parts[1].Count);
    }

    [Fact]
    public void Details_with_the_wrong_number_of_entries_or_trailing_junk_are_rejected()
    {
        var good = Details(5, (1, 1, "A"), (2, 2, "B"));
        Assert.Equal(2, RecipeDecoder.DecodeDetails(good).Components.Count);

        Assert.Throws<ParseException>(() => RecipeDecoder.DecodeDetails(good.Take(good.Length - 3).ToArray()));          // cut short
        Assert.Throws<ParseException>(() => RecipeDecoder.DecodeDetails(good.Concat(new byte[] { 9, 9 }).ToArray()));    // junk after the entries
        Assert.Throws<ParseException>(() => RecipeDecoder.DecodeDetails(new byte[40]));                                  // zeros are not a recipe
    }

    // Three details replies exactly as the live server sent them (capture of 2026-11-26, opcode 0x6002): recipe id, unused slots
    // as ZERO words (not 0xFFFFFFFF), the ingredients, then a 4-byte field 00 00 00 5F. The server's own search replies said
    // these recipes need 8, 8 and 7 components.
    private const string Real18331 = "0000479B0000000000000000000025B20000048643656C65737469616C20457373656E6365000000280D0000046E5669616C206F662044697374696C6C6564204D616E6100000032CE00000248576174657220466C61736B000000407600000443476F6C642042617200000041FF0000035D49646F6C20536B6574636800000042000000046F4C6172676520426C6F636B206F66204D6167696320436C61790000005479000002CC5363756C7074696E6720546F6F6C7300000057EA000003C4496D627565642052756279000000005F";
    private const string Real18338 = "000047A20000000000000000000025B20000048643656C65737469616C20457373656E6365000000280D0000046E5669616C206F662044697374696C6C6564204D616E6100000032CE00000248576174657220466C61736B000000407600000443476F6C642042617200000041FF0000035D49646F6C20536B6574636800000042000000046F4C6172676520426C6F636B206F66204D6167696320436C61790000005479000002CC5363756C7074696E6720546F6F6C730000005814000002FF496D6275656420426C61636B20506561726C000000005F";
    private const string Real18353 = "000047B1000000000000000000000000000025B20000048643656C65737469616C20457373656E6365000000260E00000405496E6E6F7468756C6520457373656E6365000000280D0000046E5669616C206F662044697374696C6C6564204D616E6100000032CE00000248576174657220466C61736B00000041FF0000035D49646F6C20536B6574636800000042000000046F4C6172676520426C6F636B206F66204D6167696320436C61790000005479000002CC5363756C7074696E6720546F6F6C73000000005F";

    [Fact]
    public void Real_details_replies_from_the_live_server_decode_to_their_ingredients()
    {
        var (id, parts) = RecipeDecoder.DecodeDetails(Convert.FromHexString(Real18331));
        Assert.Equal(18331u, id);
        Assert.Equal(8, parts.Count);
        Assert.Equal("Celestial Essence", parts[0].Name);
        Assert.Equal(9650u, parts[0].ItemId);
        Assert.Equal("Imbued Ruby", parts[7].Name);
        Assert.Equal(22506u, parts[7].ItemId);

        Assert.Equal(8, RecipeDecoder.DecodeDetails(Convert.FromHexString(Real18338)).Components.Count);
        var (id3, parts3) = RecipeDecoder.DecodeDetails(Convert.FromHexString(Real18353));
        Assert.Equal(18353u, id3);
        Assert.Equal(7, parts3.Count);
        Assert.Equal("Innothule Essence", parts3[1].Name);
    }

    [Fact]
    public void Details_accept_zero_or_ffffffff_filler_but_not_a_mix_and_only_the_known_trailer()
    {
        var real = Convert.FromHexString(Real18331);
        Assert.Equal(8, RecipeDecoder.DecodeDetails(real).Components.Count);

        // the same reply with the old EQEmu filler (two 0xFFFFFFFF words) still decodes
        var ff = (byte[])real.Clone();
        for (int i = 4; i < 12; i++) ff[i] = 0xFF;
        Assert.Equal(8, RecipeDecoder.DecodeDetails(ff).Components.Count);

        // one zero word and one 0xFFFFFFFF word is not either layout: the second filler word is then read as an ingredient and refused
        var mixed = (byte[])real.Clone();
        for (int i = 8; i < 12; i++) mixed[i] = 0xFF;
        Assert.Throws<ParseException>(() => RecipeDecoder.DecodeDetails(mixed));

        // no trailer, a zero-padded one and the known 00 00 00 5F all pass; any other trailing byte pattern does not
        var noTrailer = real.Take(real.Length - 4).ToArray();
        Assert.Equal(8, RecipeDecoder.DecodeDetails(noTrailer).Components.Count);
        Assert.Equal(8, RecipeDecoder.DecodeDetails(noTrailer.Concat(new byte[8]).ToArray()).Components.Count);
        Assert.Throws<ParseException>(() => RecipeDecoder.DecodeDetails(noTrailer.Concat(new byte[] { 0, 0, 1, 0x5F }).ToArray()));
        Assert.Throws<ParseException>(() => RecipeDecoder.DecodeDetails(noTrailer.Concat(new byte[] { 0x5F, 0, 0, 0 }).ToArray()));
    }

    [Fact]
    public void The_finder_learns_the_details_type_from_real_packets_and_attaches_ingredients_to_the_recipe()
    {
        var finder = new RecipeFinder();
        // three search replies first (so the reply type is known), then two real details replies on a different opcode
        finder.OnPacket(Pkt(0x6001, Reply(18331, "Unfired Idol of Brell Serilis", 335, 8, 21, 51979)));
        finder.OnPacket(Pkt(0x6001, Reply(18338, "Unfired Idol of Prexus", 335, 8, 21, 51979)));
        finder.OnPacket(Pkt(0x6001, Reply(18353, "Unfired Spiritstone of Innothule", 335, 7, 21, 51979)));
        Assert.Equal((ushort)0x6001, finder.ReplyOpcode);

        Assert.Null(finder.DetailsOpcode);
        finder.OnPacket(Pkt(0x6002, Convert.FromHexString(Real18331)));
        Assert.Null(finder.DetailsOpcode);                                                      // one recipe is not yet enough to trust
        finder.OnPacket(Pkt(0x6002, Convert.FromHexString(Real18353)));
        Assert.Equal((ushort)0x6002, finder.DetailsOpcode);

        var idol = finder.Records.Single(r => r.RecipeId == 18331);
        Assert.Equal(8, idol.Components.Count);
        Assert.Equal((int)idol.ComponentCount, idol.Components.Sum(c => c.Count));              // the server's own count agrees
        Assert.Equal(7, finder.Records.Single(r => r.RecipeId == 18353).Components.Count);
    }

    // A recipe of the Favors of Fortune beta, captured 2026-11-26: the search found ONE recipe, so only one reply packet exists.
    // Recipe 74393 is the same id the Artisan data uses; its three ingredients and trivial 510 agree with that data. The 4-byte
    // field at the end was 00 00 00 3B here and 00 00 00 5F in the pottery replies, so it is a value that varies.
    private const string RealWristArmorDetails = "0001229900000000000000000000000000000000000000000000000000000000000027500000023E536577696E67204E6565646C6500000086CA000002AB53696C6B20577269737462616E642054656D706C617465205061747465726E000002A2D4000037FD466F7373696C697A6564204B69736D6574205472616E736D6F67726966616E74205061746368000000003B";

    [Fact]
    public void A_single_recipe_search_is_enough_on_the_known_packet_types()
    {
        var finder = new RecipeFinder();
        var record = finder.OnPacket(Pkt(RecipeFinder.KnownReplyOpcode, Reply(74393, "Forlorn Wrist Armor (Sewing)", 510, 3, 16, 51977)));
        Assert.NotNull(record);
        Assert.Equal(RecipeFinder.KnownReplyOpcode, finder.ReplyOpcode);
        Assert.Equal(1, finder.Count);

        var done = finder.OnPacket(Pkt(RecipeFinder.KnownDetailsOpcode, Convert.FromHexString(RealWristArmorDetails)));
        Assert.NotNull(done);
        Assert.Equal(RecipeFinder.KnownDetailsOpcode, finder.DetailsOpcode);
        var r = finder.Records.Single();
        Assert.Equal(74393u, r.RecipeId);
        Assert.Equal(510u, r.Trivial);
        Assert.Equal(new[] { "Sewing Needle", "Silk Wristband Template Pattern", "Fossilized Kismet Transmogrifant Patch" }, r.Components.Select(c => c.Name).ToArray());
        Assert.Equal((int)r.ComponentCount, r.Components.Sum(c => c.Count));
    }

    [Fact]
    public void The_known_packet_types_are_a_shortcut_not_a_requirement_and_junk_on_them_is_refused()
    {
        var finder = new RecipeFinder();
        // junk with the known opcode is not accepted, and does not stop the type being learned from another opcode
        Assert.Null(finder.OnPacket(Pkt(RecipeFinder.KnownReplyOpcode, new byte[84])));
        Assert.Null(finder.ReplyOpcode);
        Assert.Null(finder.OnPacket(Pkt(0x7777, Reply(1, "Fine Steel Short Sword"))));
        Assert.Null(finder.OnPacket(Pkt(0x7777, Reply(2, "Fine Steel Dagger"))));
        Assert.NotNull(finder.OnPacket(Pkt(0x7777, Reply(3, "Fine Steel Rapier"))));
        Assert.Equal((ushort)0x7777, finder.ReplyOpcode);

        // a client-to-server request is never a reply
        var other = new RecipeFinder();
        Assert.Null(other.OnPacket(Pkt(RecipeFinder.KnownReplyOpcode, Reply(5, "Fine Steel Dagger"), clientToServer: true)));
        Assert.Equal(0, other.Count);
    }

    private static string TempFolder()
    {
        var dir = Path.Combine(Path.GetTempPath(), "eqc-recipes-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(dir);
        return dir;
    }

    private static string RecipeLine(uint id, string name, string components = "[]") =>
        "{\"recipe_id\":" + id + ",\"name\":\"" + name + "\",\"trivial\":100,\"component_count\":3,\"object_type\":0,\"container_item_id\":0,\"components\":" + components + "}";

    [Fact]
    public void Ingredients_of_a_recipe_searched_before_capture_started_are_merged_into_the_saved_recipe()
    {
        var dir = TempFolder();
        try
        {
            File.WriteAllLines(Path.Combine(dir, "recipes.jsonl"), new[] { RecipeLine(74393, "Forlorn Wrist Armor (Sewing)"), RecipeLine(5, "Other Recipe") });
            using var engine = new CollectorEngine(dir);
            // only the details reply arrives (the search was made before this capture began)
            engine.OnApp(Pkt(RecipeFinder.KnownDetailsOpcode, Convert.FromHexString(RealWristArmorDetails)));
            Assert.Equal(2, engine.FlushRecipes());

            var lines = File.ReadAllLines(Path.Combine(dir, "recipes.jsonl"));
            Assert.Equal(2, lines.Length);
            Assert.Contains(lines, l => l.Contains("\"recipe_id\":74393") && l.Contains("Forlorn Wrist Armor (Sewing)") && l.Contains("Sewing Needle") && l.Contains("Fossilized Kismet Transmogrifant Patch"));
            Assert.Contains(lines, l => l.Contains("Other Recipe"));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Ingredients_of_a_recipe_that_is_not_on_disk_are_not_invented_a_name()
    {
        var dir = TempFolder();
        try
        {
            using var engine = new CollectorEngine(dir);
            engine.OnApp(Pkt(RecipeFinder.KnownDetailsOpcode, Convert.FromHexString(RealWristArmorDetails)));
            Assert.Equal(0, engine.FlushRecipes());          // no name, trivial or container to write the recipe with: nothing is saved
            Assert.False(File.Exists(Path.Combine(dir, "recipes.jsonl")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Recipes_captured_while_recipes_jsonl_cannot_be_read_survive_a_second_failed_run_and_are_merged_back_later()
    {
        var dir = TempFolder();
        var main = Path.Combine(dir, "recipes.jsonl");
        try
        {
            File.WriteAllLines(main, new[] { RecipeLine(1, "Old Recipe") });
            FileStream? gate = new(main, FileMode.Open, FileAccess.Read, FileShare.None);      // a share violation: reading fails with an IOException
            try { File.ReadAllText(main); gate.Dispose(); return; }                            // this platform does not enforce it: nothing to test
            catch (IOException) { }

            using (var first = new CollectorEngine(dir))
            {
                first.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(10, "First Run Recipe")));
                Assert.Equal(1, first.FlushRecipes());
            }
            using (var second = new CollectorEngine(dir))
            {
                second.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(11, "Second Run Recipe")));
                Assert.Equal(2, second.FlushRecipes());                                         // the first run's recipe is kept, not replaced
            }
            var partial = Directory.GetFiles(dir, "recipes.partial*.jsonl").Single();
            var text = File.ReadAllText(partial);
            Assert.Contains("First Run Recipe", text);
            Assert.Contains("Second Run Recipe", text);

            gate.Dispose();                                                                     // recipes.jsonl can be read again
            using (var third = new CollectorEngine(dir))
            {
                third.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(12, "Third Run Recipe")));
                Assert.Equal(4, third.FlushRecipes());
            }
            var all = File.ReadAllText(main);
            foreach (var name in new[] { "Old Recipe", "First Run Recipe", "Second Run Recipe", "Third Run Recipe" }) Assert.Contains(name, all);
            Assert.Empty(Directory.GetFiles(dir, "recipes.partial*.jsonl"));                    // folded in, so the fallback is removed
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_fallback_file_left_by_an_earlier_run_is_merged_even_when_recipes_jsonl_does_not_exist()
    {
        var dir = TempFolder();
        try
        {
            File.WriteAllLines(Path.Combine(dir, "recipes.partial.jsonl"), new[] { RecipeLine(20, "Left In Fallback") });
            using var engine = new CollectorEngine(dir);
            engine.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(21, "New Recipe")));
            Assert.Equal(2, engine.FlushRecipes());
            var text = File.ReadAllText(Path.Combine(dir, "recipes.jsonl"));
            Assert.Contains("Left In Fallback", text);
            Assert.Contains("New Recipe", text);
            Assert.False(File.Exists(Path.Combine(dir, "recipes.partial.jsonl")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void The_finder_learns_the_reply_type_after_three_different_recipes_and_keeps_the_early_ones()
    {
        var finder = new RecipeFinder();
        Assert.Null(finder.OnPacket(Pkt(0x1234, Reply(1, "Fine Steel Short Sword"))));
        Assert.Null(finder.OnPacket(Pkt(0x1234, Reply(1, "Fine Steel Short Sword"))));     // the same recipe twice is not two
        Assert.Null(finder.ReplyOpcode);
        Assert.Null(finder.OnPacket(Pkt(0x1234, Reply(2, "Fine Steel Dagger"))));
        var third = finder.OnPacket(Pkt(0x1234, Reply(3, "Fine Steel Rapier")));
        Assert.NotNull(third);
        Assert.Equal((ushort)0x1234, finder.ReplyOpcode);
        Assert.Equal(3, finder.Count);

        finder.OnPacket(Pkt(0x1234, Reply(4, "Fine Steel Axe")));
        Assert.Equal(4, finder.Count);
        finder.OnPacket(Pkt(0x9999, Reply(5, "Not This Opcode")));                           // another opcode is ignored once one is known
        Assert.Equal(4, finder.Count);
    }

    [Fact]
    public void Client_packets_and_other_traffic_never_teach_the_finder()
    {
        var finder = new RecipeFinder();
        for (uint i = 1; i <= 10; i++) finder.OnPacket(Pkt(0x1234, Reply(i, "Fine Steel Short Sword " + i), clientToServer: true));
        Assert.Null(finder.ReplyOpcode);

        var rng = new Random(7);
        for (int i = 0; i < 20000; i++)
        {
            var junk = new byte[rng.Next(18, 400)];
            rng.NextBytes(junk);
            finder.OnPacket(Pkt((ushort)rng.Next(0x100, 0xFFFF), junk));
        }
        Assert.Null(finder.ReplyOpcode);
        Assert.Null(finder.DetailsOpcode);
        Assert.Equal(0, finder.Count);
    }

    [Fact]
    public void Ingredients_join_their_recipe_whichever_arrives_first()
    {
        var finder = new RecipeFinder();
        // details first: two of them teach the details type, but there is no recipe to attach them to yet
        finder.OnPacket(Pkt(0x2222, Details(10, (100, 1, "Ore"))));
        finder.OnPacket(Pkt(0x2222, Details(11, (101, 2, "Bar"), (101, 2, "Bar"))));
        Assert.Equal((ushort)0x2222, finder.DetailsOpcode);
        Assert.Equal(2, finder.OrphanDetails.Count);

        finder.OnPacket(Pkt(0x1111, Reply(10, "Ore Bar")));
        finder.OnPacket(Pkt(0x1111, Reply(11, "Bar Plate")));
        finder.OnPacket(Pkt(0x1111, Reply(12, "Bar Helm")));
        Assert.Empty(finder.OrphanDetails);

        var byId = finder.Records.ToDictionary(r => r.RecipeId);
        Assert.Single(byId[10].Components);
        Assert.Equal(2, byId[11].Components[0].Count);
        Assert.Empty(byId[12].Components);

        // a search reply seen again keeps the ingredients already known
        finder.OnPacket(Pkt(0x1111, Reply(10, "Ore Bar", trivial: 55)));
        Assert.Equal(55u, finder.Records.First(r => r.RecipeId == 10).Trivial);
        Assert.Single(finder.Records.First(r => r.RecipeId == 10).Components);
    }

    [Fact]
    public void The_recipe_file_merges_with_what_it_already_holds()
    {
        var dir = Path.Combine(Path.GetTempPath(), "eqc-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "recipes.jsonl"),
                "{\"recipe_id\":7,\"name\":\"Old Recipe\",\"trivial\":10,\"component_count\":1,\"object_type\":0,\"container_item_id\":0,\"components\":[{\"item_id\":5,\"icon\":1,\"name\":\"Kept\",\"count\":1}]}\n" +
                "not json at all\n");

            using var engine = new CollectorEngine(dir);
            Assert.Equal(0, engine.FlushRecipes());           // nothing found this run: nothing is written, the file stays as it was
            Assert.Contains("Old Recipe", File.ReadAllText(Path.Combine(dir, "recipes.jsonl")));
        }
        finally
        {
            Directory.Delete(dir, true);
        }
    }

    [Fact]
    public void RecipeToDictionary_lists_the_ingredients()
    {
        var rec = new RecipeRecord { RecipeId = 9, Name = "X Y Z", Trivial = 12, ComponentCount = 2, Components = new() { new RecipeComponent { ItemId = 4, Icon = 5, Name = "Part", Count = 2 } } };
        var d = CollectorEngine.RecipeToDictionary(rec);
        Assert.Equal(9u, d["recipe_id"]);
        var comps = Assert.IsType<List<Dictionary<string, object>>>(d["components"]);
        Assert.Equal(2, comps[0]["count"]);
    }
}
