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

    private static string RecipeLine(uint id, string name, string components = "[]", double at = 0) =>
        "{\"recipe_id\":" + id + ",\"name\":\"" + name + "\",\"trivial\":100,\"component_count\":3,\"object_type\":0,\"container_item_id\":0,"
        + "\"captured_at\":" + at.ToString(System.Globalization.CultureInfo.InvariantCulture) + ",\"components_at\":" + at.ToString(System.Globalization.CultureInfo.InvariantCulture)
        + ",\"components\":" + components + "}";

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
        FileStream? gate = null;
        var main = Path.Combine(dir, "recipes.jsonl");
        try
        {
            File.WriteAllLines(main, new[] { RecipeLine(1, "Old Recipe") });
            gate = new(main, FileMode.Open, FileAccess.Read, FileShare.None);      // a share violation: reading fails with an IOException
            try { File.ReadAllText(main); gate!.Dispose(); return; }                            // this platform does not enforce it: nothing to test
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

            gate!.Dispose();                                                                     // recipes.jsonl can be read again
            using (var third = new CollectorEngine(dir))
            {
                third.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(12, "Third Run Recipe")));
                Assert.Equal(4, third.FlushRecipes());
            }
            var all = File.ReadAllText(main);
            foreach (var name in new[] { "Old Recipe", "First Run Recipe", "Second Run Recipe", "Third Run Recipe" }) Assert.Contains(name, all);
            Assert.Empty(Directory.GetFiles(dir, "recipes.partial*.jsonl"));                    // folded in, so the fallback is removed
        }
        finally { gate?.Dispose(); Directory.Delete(dir, true); }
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
    public void Lines_with_a_recipe_id_that_is_not_a_number_count_as_damaged_and_do_not_stop_the_run()
    {
        var dir = TempFolder();
        try
        {
            File.WriteAllLines(Path.Combine(dir, "recipes.jsonl"), new[]
            {
                RecipeLine(1, "Good Recipe"),
                "{\"recipe_id\":\"7\",\"name\":\"String Id\"}",
                "{\"recipe_id\":null,\"name\":\"Null Id\"}",
                "{\"recipe_id\":1.5,\"name\":\"Fraction Id\"}",
                "{\"recipe_id\":-3,\"name\":\"Negative Id\"}",
                "[1,2,3]",
            });
            using var engine = new CollectorEngine(dir);       // used to throw InvalidOperationException from the constructor
            engine.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(2, "New Recipe")));
            Assert.Equal(2, engine.FlushRecipes());
            var text = File.ReadAllText(Path.Combine(dir, "recipes.jsonl"));
            Assert.Contains("Good Recipe", text);
            Assert.Contains("New Recipe", text);
            Assert.DoesNotContain("String Id", text);
            Assert.Single(Directory.GetFiles(dir, "recipes.jsonl.damaged-*"));      // the original, damaged lines and all, is kept aside
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_damaged_recipes_file_is_not_replaced_when_its_backup_cannot_be_made()
    {
        var dir = TempFolder();
        var main = Path.Combine(dir, "recipes.jsonl");
        try
        {
            File.WriteAllLines(main, new[] { RecipeLine(1, "Good Recipe"), "{ this line is damaged" });
            var original = File.ReadAllText(main);
            using var engine = new CollectorEngine(dir);
            // make the backup name taken for every second the save could fall in: File.Copy(overwrite: false) then fails
            for (int i = -2; i <= 5; i++) File.WriteAllText(main + ".damaged-" + DateTime.Now.AddSeconds(i).ToString("yyyyMMdd-HHmmss"), "taken");
            engine.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(2, "New Recipe")));
            Assert.Equal(2, engine.FlushRecipes());

            Assert.Equal(original, File.ReadAllText(main));                       // the damaged original is untouched
            var fallback = File.ReadAllText(Path.Combine(dir, "recipes.partial.jsonl"));
            Assert.Contains("Good Recipe", fallback);
            Assert.Contains("New Recipe", fallback);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_fallback_file_that_survives_a_failed_delete_cannot_roll_back_what_recipes_jsonl_already_holds()
    {
        var dir = TempFolder();
        try
        {
            var newer = "[{\"item_id\":1,\"icon\":1,\"name\":\"Newer Ingredient\",\"count\":1}]";
            var older = "[{\"item_id\":2,\"icon\":2,\"name\":\"Older Ingredient\",\"count\":1}]";
            File.WriteAllLines(Path.Combine(dir, "recipes.jsonl"), new[] { RecipeLine(5, "Recipe Five", newer, at: 200) });
            File.WriteAllLines(Path.Combine(dir, "recipes.partial.jsonl"), new[] { RecipeLine(5, "Recipe Five", older, at: 100), RecipeLine(6, "Only In Fallback") });   // captured earlier: already merged once

            using var engine = new CollectorEngine(dir);
            engine.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(7, "Recipe Seven")));
            Assert.Equal(3, engine.FlushRecipes());

            var lines = File.ReadAllLines(Path.Combine(dir, "recipes.jsonl"));
            Assert.Contains(lines, l => l.Contains("\"recipe_id\":5") && l.Contains("Newer Ingredient") && !l.Contains("Older Ingredient"));
            Assert.Contains(lines, l => l.Contains("Only In Fallback"));            // an unmerged fallback still contributes recipes it alone has
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Repeats_of_one_recipe_on_an_unknown_packet_type_do_not_use_up_the_budget_for_learning_types()
    {
        var finder = new RecipeFinder();
        for (int i = 0; i < 6000; i++) finder.OnPacket(Pkt(0x7001, Reply(1, "Fine Steel Short Sword")));
        Assert.Null(finder.ReplyOpcode);
        for (uint id = 10; id < 13; id++) finder.OnPacket(Pkt(0x7002, Reply(id, "Recipe " + id)));
        Assert.Equal((ushort)0x7002, finder.ReplyOpcode);                          // before the fix the 5,000-candidate budget was already gone

        var details = new RecipeFinder();
        var packet = Convert.FromHexString(Real18331);
        for (int i = 0; i < 6000; i++) details.OnPacket(Pkt(0x7003, packet));
        details.OnPacket(Pkt(0x7004, Convert.FromHexString(Real18331)));
        details.OnPacket(Pkt(0x7004, Convert.FromHexString(Real18353)));
        Assert.Equal((ushort)0x7004, details.DetailsOpcode);
    }

    [Fact]
    public void A_search_reply_must_be_exactly_84_bytes_even_on_the_known_packet_type()
    {
        var longer = Reply(74393, "Forlorn Wrist Armor (Sewing)", 510, 3, 16, 51977).Concat(new byte[40]).ToArray();
        Assert.Throws<ParseException>(() => RecipeDecoder.DecodeReply(longer));

        var finder = new RecipeFinder();
        Assert.Null(finder.OnPacket(Pkt(RecipeFinder.KnownReplyOpcode, longer)));
        Assert.Null(finder.ReplyOpcode);
        Assert.Equal(0, finder.Count);
        Assert.NotNull(finder.OnPacket(Pkt(RecipeFinder.KnownReplyOpcode, Reply(74393, "Forlorn Wrist Armor (Sewing)", 510, 3, 16, 51977))));
    }

    [Fact]
    public void A_failed_recipe_save_is_reported_as_a_failure_and_succeeds_when_it_can_be_retried()
    {
        var dir = TempFolder();
        FileStream? gate = null;
        var main = Path.Combine(dir, "recipes.jsonl");
        try
        {
            File.WriteAllLines(main, new[] { RecipeLine(1, "Good Recipe") });
            using var engine = new CollectorEngine(dir);
            engine.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(2, "New Recipe")));

            gate = new FileStream(main, FileMode.Open, FileAccess.Read, FileShare.None);        // recipes.jsonl cannot be read at save time
            try { File.ReadAllText(main); gate!.Dispose(); return; }                                 // not enforced on this platform: nothing to test
            catch (IOException) { }

            Assert.Equal(0, engine.FlushRecipes());
            Assert.True(engine.RecipeWriteFailed);
            gate!.Dispose();
            Assert.DoesNotContain("New Recipe", File.ReadAllText(main));                           // left exactly as it was

            Assert.Equal(2, engine.FlushRecipes());                                                // retried: now it is saved
            Assert.False(engine.RecipeWriteFailed);
            Assert.Contains("New Recipe", File.ReadAllText(main));
        }
        finally { gate?.Dispose(); Directory.Delete(dir, true); }
    }

    [Fact]
    public void Two_runs_sharing_a_results_folder_do_not_overwrite_each_others_recipes()
    {
        var dir = TempFolder();
        try
        {
            File.WriteAllLines(Path.Combine(dir, "recipes.jsonl"), new[] { RecipeLine(1, "Shared Start") });
            using var a = new CollectorEngine(dir);          // both start from the same snapshot of the file
            using var b = new CollectorEngine(dir);
            a.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(10, "Saved By A")));
            b.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(11, "Saved By B")));
            Assert.Equal(2, a.FlushRecipes());
            Assert.Equal(3, b.FlushRecipes());               // B re-reads the file inside the save lock and keeps A's recipe

            var text = File.ReadAllText(Path.Combine(dir, "recipes.jsonl"));
            foreach (var name in new[] { "Shared Start", "Saved By A", "Saved By B" }) Assert.Contains(name, text);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Two_runs_that_both_fall_back_because_recipes_jsonl_is_unreadable_keep_each_others_recipes()
    {
        var dir = TempFolder();
        FileStream? gate = null;
        var main = Path.Combine(dir, "recipes.jsonl");
        try
        {
            File.WriteAllLines(main, new[] { RecipeLine(1, "Old Recipe") });
            gate = new FileStream(main, FileMode.Open, FileAccess.Read, FileShare.None);          // recipes.jsonl cannot be read by either run
            try { File.ReadAllText(main); gate!.Dispose(); return; }                                    // not enforced on this platform: nothing to test
            catch (IOException) { }

            using var a = new CollectorEngine(dir);          // both start before either has saved, so both use the same fallback file
            using var b = new CollectorEngine(dir);
            a.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(10, "Saved By A")));
            b.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(11, "Saved By B")));
            Assert.Equal(1, a.FlushRecipes());
            Assert.Equal(2, b.FlushRecipes());               // B re-reads the fallback file inside the save lock and keeps A's recipe

            var text = File.ReadAllText(Path.Combine(dir, "recipes.partial.jsonl"));
            Assert.Contains("Saved By A", text);
            Assert.Contains("Saved By B", text);
            gate!.Dispose();
            Assert.Contains("Old Recipe", File.ReadAllText(main));                                    // the original was never touched
        }
        finally { gate?.Dispose(); Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_run_still_saves_when_an_earlier_fallback_file_cannot_be_read()
    {
        var dir = TempFolder();
        var main = Path.Combine(dir, "recipes.jsonl");
        var oldFallback = Path.Combine(dir, "recipes.partial.jsonl");
        FileStream? gate = null, gate2 = null;
        try
        {
            File.WriteAllLines(main, new[] { RecipeLine(1, "Old Recipe") });
            File.WriteAllLines(oldFallback, new[] { RecipeLine(2, "In The Old Fallback") });
            gate = new FileStream(main, FileMode.Open, FileAccess.Read, FileShare.None);
            gate2 = new FileStream(oldFallback, FileMode.Open, FileAccess.Read, FileShare.None);
            try { File.ReadAllText(main); gate.Dispose(); gate2.Dispose(); return; }                 // not enforced on this platform: nothing to test
            catch (IOException) { }

            using var engine = new CollectorEngine(dir);          // neither file can be read: this run picks a fallback file of its own
            engine.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(10, "This Run")));
            Assert.Equal(1, engine.FlushRecipes());               // used to fail: re-reading the unreadable old fallback aborted the save
            Assert.False(engine.RecipeWriteFailed);

            var own = Directory.GetFiles(dir, "recipes.partial-*.jsonl").Single();
            Assert.Contains("This Run", File.ReadAllText(own));
            gate2.Dispose();
            Assert.Contains("In The Old Fallback", File.ReadAllText(oldFallback));                    // the unreadable file was left exactly as it was
        }
        finally { gate?.Dispose(); gate2?.Dispose(); Directory.Delete(dir, true); }
    }

    [Fact]
    public void Two_runs_whose_damaged_file_backup_fails_share_the_fallback_without_overwriting_each_other()
    {
        var dir = TempFolder();
        var main = Path.Combine(dir, "recipes.jsonl");
        try
        {
            File.WriteAllLines(main, new[] { RecipeLine(1, "Good Recipe"), "{ this line is damaged" });
            var original = File.ReadAllText(main);
            using var a = new CollectorEngine(dir);              // both read the damaged file before either has saved
            using var b = new CollectorEngine(dir);
            for (int i = -2; i <= 5; i++) File.WriteAllText(main + ".damaged-" + DateTime.Now.AddSeconds(i).ToString("yyyyMMdd-HHmmss"), "taken");   // no backup can be made
            a.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(10, "Saved By A")));
            b.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(11, "Saved By B")));
            Assert.Equal(2, a.FlushRecipes());                   // Good Recipe + A
            Assert.Equal(3, b.FlushRecipes());                   // B switches to the same fallback and reads A's save first

            var fallback = File.ReadAllText(Path.Combine(dir, "recipes.partial.jsonl"));
            foreach (var name in new[] { "Good Recipe", "Saved By A", "Saved By B" }) Assert.Contains(name, fallback);
            Assert.Equal(original, File.ReadAllText(main));      // the damaged original is untouched
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_later_save_does_not_replay_a_record_this_run_already_saved_over_newer_data_from_another_run()
    {
        var dir = TempFolder();
        try
        {
            using var a = new CollectorEngine(dir);
            using var b = new CollectorEngine(dir);
            a.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(5, "Recipe Five", trivial: 100)));
            Assert.Equal(1, a.FlushRecipes());
            b.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(5, "Recipe Five", trivial: 200), time: 2));       // another run saves a correction for recipe 5, captured later
            Assert.Equal(1, b.FlushRecipes());
            Assert.Contains("\"trivial\":200", File.ReadAllText(Path.Combine(dir, "recipes.jsonl")));

            a.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(6, "Recipe Six")));                      // an unrelated recipe: A must not put its old copy of 5 back
            Assert.Equal(2, a.FlushRecipes());
            var lines = File.ReadAllLines(Path.Combine(dir, "recipes.jsonl"));
            Assert.Contains(lines, l => l.Contains("\"recipe_id\":5") && l.Contains("\"trivial\":200"));
            Assert.Contains(lines, l => l.Contains("\"recipe_id\":6"));

            // a retry after a failed write still carries the pending record (nothing was marked as saved)
            var c = new CollectorEngine(dir);
            c.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(7, "Recipe Seven")));
            Assert.Equal(3, c.FlushRecipes());
            Assert.Equal(3, c.FlushRecipes());               // nothing new: the file is left as it is and still holds everything
            c.Dispose();
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_fallback_file_is_read_under_the_save_lock_so_what_another_run_added_to_it_is_not_deleted_unseen()
    {
        var dir = TempFolder();
        var partial = Path.Combine(dir, "recipes.partial.jsonl");
        try
        {
            File.WriteAllLines(Path.Combine(dir, "recipes.jsonl"), new[] { RecipeLine(1, "Old Recipe") });
            File.WriteAllLines(partial, new[] { RecipeLine(10, "In Fallback At Startup") });
            using var engine = new CollectorEngine(dir);                       // loads the fallback as it is now: recipe 10 only
            File.WriteAllLines(partial, new[] { RecipeLine(10, "In Fallback At Startup"), RecipeLine(11, "Added Later By Another Run") });
            engine.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(12, "This Run")));
            Assert.Equal(4, engine.FlushRecipes());

            var text = File.ReadAllText(Path.Combine(dir, "recipes.jsonl"));
            foreach (var name in new[] { "Old Recipe", "In Fallback At Startup", "Added Later By Another Run", "This Run" }) Assert.Contains(name, text);
            Assert.False(File.Exists(partial));                               // deleted only after everything in it was saved
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_run_that_could_not_read_recipes_jsonl_at_startup_saves_to_it_once_it_can_be_read_again()
    {
        var dir = TempFolder();
        var main = Path.Combine(dir, "recipes.jsonl");
        FileStream? gate = null;
        try
        {
            File.WriteAllLines(main, new[] { RecipeLine(74393, "Forlorn Wrist Armor (Sewing)") });         // the recipe's search metadata exists only here
            gate = new FileStream(main, FileMode.Open, FileAccess.Read, FileShare.None);
            try { File.ReadAllText(main); gate.Dispose(); return; }                                          // not enforced on this platform: nothing to test
            catch (IOException) { }

            using var engine = new CollectorEngine(dir);                                                     // startup: recipes.jsonl is locked
            engine.OnApp(Pkt(RecipeFinder.KnownDetailsOpcode, Convert.FromHexString(RealWristArmorDetails))); // only the details arrive
            gate.Dispose();                                                                                  // recipes.jsonl is readable again

            Assert.Equal(1, engine.FlushRecipes());
            Assert.False(engine.RecipeWriteFailed);
            var text = File.ReadAllText(main);
            Assert.Contains("Forlorn Wrist Armor (Sewing)", text);
            Assert.Contains("Sewing Needle", text);                                                          // the ingredients were not dropped
            Assert.Empty(Directory.GetFiles(dir, "recipes.partial*.jsonl"));
        }
        finally { gate?.Dispose(); Directory.Delete(dir, true); }
    }

    [Fact]
    public void Ingredients_that_cannot_be_applied_because_recipes_jsonl_is_unreadable_are_reported_as_a_failed_save()
    {
        var dir = TempFolder();
        var main = Path.Combine(dir, "recipes.jsonl");
        FileStream? gate = null;
        try
        {
            File.WriteAllLines(main, new[] { RecipeLine(74393, "Forlorn Wrist Armor (Sewing)") });         // the recipe's metadata exists only here
            gate = new FileStream(main, FileMode.Open, FileAccess.Read, FileShare.None);
            try { File.ReadAllText(main); gate.Dispose(); return; }                                          // not enforced on this platform: nothing to test
            catch (IOException) { }

            using var engine = new CollectorEngine(dir);
            engine.OnApp(Pkt(RecipeFinder.KnownDetailsOpcode, Convert.FromHexString(RealWristArmorDetails)));
            Assert.Equal(0, engine.FlushRecipes());
            Assert.True(engine.RecipeWriteFailed);                                                           // a command-line run would exit non-zero

            gate.Dispose();                                                                                  // readable again: the same ingredients are now saved
            Assert.Equal(1, engine.FlushRecipes());
            Assert.False(engine.RecipeWriteFailed);
            Assert.Contains("Sewing Needle", File.ReadAllText(main));
        }
        finally { gate?.Dispose(); Directory.Delete(dir, true); }
    }

    [Fact]
    public void Ingredients_for_a_recipe_that_is_nowhere_on_file_are_skipped_without_a_failure()
    {
        var dir = TempFolder();
        try
        {
            using var engine = new CollectorEngine(dir);
            engine.OnApp(Pkt(RecipeFinder.KnownDetailsOpcode, Convert.FromHexString(RealWristArmorDetails)));
            Assert.Equal(0, engine.FlushRecipes());                 // nothing to write: no name, trivial or container for this recipe
            Assert.False(engine.RecipeWriteFailed);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_fallback_written_after_recipes_jsonl_last_changed_keeps_its_newer_records()
    {
        var dir = TempFolder();
        try
        {
            var oldIngredients = "[{\"item_id\":2,\"icon\":2,\"name\":\"Old Ingredient\",\"count\":1}]";
            var correctedIngredients = "[{\"item_id\":1,\"icon\":1,\"name\":\"Corrected Ingredient\",\"count\":1}]";
            File.WriteAllLines(Path.Combine(dir, "recipes.jsonl"), new[] { RecipeLine(5, "Recipe Five", oldIngredients, at: 100) });
            File.WriteAllLines(Path.Combine(dir, "recipes.partial.jsonl"), new[] { RecipeLine(5, "Recipe Five", correctedIngredients, at: 200) });   // captured later, while recipes.jsonl was unreadable
            File.SetLastWriteTimeUtc(Path.Combine(dir, "recipes.partial.jsonl"), DateTime.UtcNow.AddHours(-3));      // the file times do not matter: only the capture times do

            using var engine = new CollectorEngine(dir);
            engine.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(7, "Recipe Seven")));
            Assert.Equal(2, engine.FlushRecipes());

            var lines = File.ReadAllLines(Path.Combine(dir, "recipes.jsonl"));
            Assert.Contains(lines, l => l.Contains("\"recipe_id\":5") && l.Contains("Corrected Ingredient") && !l.Contains("Old Ingredient"));
            Assert.False(File.Exists(Path.Combine(dir, "recipes.partial.jsonl")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Unsaved_ingredients_stay_pending_when_a_fallback_write_succeeds_for_another_recipe()
    {
        var dir = TempFolder();
        var main = Path.Combine(dir, "recipes.jsonl");
        FileStream? gate = null;
        try
        {
            File.WriteAllLines(main, new[] { RecipeLine(74393, "Forlorn Wrist Armor (Sewing)") });         // metadata for this recipe exists only here
            gate = new FileStream(main, FileMode.Open, FileAccess.Read, FileShare.None);
            try { File.ReadAllText(main); gate.Dispose(); return; }                                          // not enforced on this platform: nothing to test
            catch (IOException) { }

            using var engine = new CollectorEngine(dir);
            engine.OnApp(Pkt(RecipeFinder.KnownDetailsOpcode, Convert.FromHexString(RealWristArmorDetails)));   // ingredients with nowhere to go yet
            engine.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(10, "Another Recipe")));                      // and a recipe that can be saved to the fallback

            Assert.Equal(1, engine.FlushRecipes());                          // the fallback write itself works
            Assert.True(engine.RecipeWriteFailed);                           // but the ingredients are not saved, so this is not a success
            Assert.Contains("Another Recipe", File.ReadAllText(Path.Combine(dir, "recipes.partial.jsonl")));

            gate.Dispose();                                                  // recipes.jsonl readable again: the retry applies them
            Assert.Equal(2, engine.FlushRecipes());
            Assert.False(engine.RecipeWriteFailed);
            var text = File.ReadAllText(main);
            Assert.Contains("Sewing Needle", text);
            Assert.Contains("Another Recipe", text);
            Assert.False(File.Exists(Path.Combine(dir, "recipes.partial.jsonl")));
        }
        finally { gate?.Dispose(); Directory.Delete(dir, true); }
    }

    [Fact]
    public void An_ingredients_only_update_does_not_rewrite_search_data_another_run_corrected()
    {
        var dir = TempFolder();
        try
        {
            using var a = new CollectorEngine(dir);
            using var b = new CollectorEngine(dir);
            a.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(74393, "Forlorn Wrist Armor (Sewing)", trivial: 100, count: 3)));
            Assert.Equal(1, a.FlushRecipes());
            b.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(74393, "Forlorn Wrist Armor (Sewing)", trivial: 200, count: 3), time: 2));    // another run saves a correction, captured later
            Assert.Equal(1, b.FlushRecipes());

            a.OnApp(Pkt(RecipeFinder.KnownDetailsOpcode, Convert.FromHexString(RealWristArmorDetails), time: 3));                      // A now receives only the ingredients
            Assert.Equal(1, a.FlushRecipes());

            var line = File.ReadAllLines(Path.Combine(dir, "recipes.jsonl")).Single();
            Assert.Contains("\"trivial\":200", line);                       // the correction stands
            Assert.Contains("Sewing Needle", line);                         // and the ingredients were added to it
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_search_data_only_update_keeps_the_ingredients_another_run_corrected()
    {
        var dir = TempFolder();
        try
        {
            using var a = new CollectorEngine(dir);
            using var b = new CollectorEngine(dir);
            a.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(74393, "Forlorn Wrist Armor (Sewing)", 510, 3, 16, 51977)));
            a.OnApp(Pkt(RecipeFinder.KnownDetailsOpcode, Convert.FromHexString(RealWristArmorDetails)));
            Assert.Equal(1, a.FlushRecipes());
            b.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(74393, "Forlorn Wrist Armor (Sewing)", 510, 3, 16, 51977), time: 2));
            b.OnApp(Pkt(RecipeFinder.KnownDetailsOpcode, Details(74393, (1, 1, "Corrected Ingredient")), time: 2));            // another run saves corrected ingredients, captured later
            Assert.Equal(1, b.FlushRecipes());

            a.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(74393, "Forlorn Wrist Armor (Sewing)", 510, 3, 16, 99999), time: 3));   // A: only the container changed, captured last
            Assert.Equal(1, a.FlushRecipes());

            var line = File.ReadAllLines(Path.Combine(dir, "recipes.jsonl")).Single();
            Assert.Contains("\"container_item_id\":99999", line);          // the new search data is saved
            Assert.Contains("Corrected Ingredient", line);                 // and the other run's ingredients stand
            Assert.DoesNotContain("Sewing Needle", line);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Replacing_the_ingredients_of_a_details_only_recipe_marks_the_save_pending()
    {
        var dir = TempFolder();
        try
        {
            File.WriteAllLines(Path.Combine(dir, "recipes.jsonl"), new[] { RecipeLine(74393, "Forlorn Wrist Armor (Sewing)") });
            using var engine = new CollectorEngine(dir);
            engine.OnApp(Pkt(RecipeFinder.KnownDetailsOpcode, Convert.FromHexString(RealWristArmorDetails)));
            Assert.True(engine.RecipesDirty);
            Assert.Equal(1, engine.FlushRecipes());
            Assert.False(engine.RecipesDirty);

            engine.OnApp(Pkt(RecipeFinder.KnownDetailsOpcode, Details(74393, (1, 1, "Replaced Ingredient")), time: 2));   // same recipe, new list, captured later: the count of recipes does not change
            Assert.True(engine.RecipesDirty);                                                                    // so autosave would never have saved it before
            Assert.Equal(1, engine.FlushRecipes());
            Assert.Contains("Replaced Ingredient", File.ReadAllText(Path.Combine(dir, "recipes.jsonl")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_fallback_that_could_not_be_read_during_a_save_still_wins_later_by_its_capture_time()
    {
        var dir = TempFolder();
        var partial = Path.Combine(dir, "recipes.partial.jsonl");
        FileStream? gate = null;
        try
        {
            var oldIngredients = "[{\"item_id\":2,\"icon\":2,\"name\":\"Old Ingredient\",\"count\":1}]";
            var corrected = "[{\"item_id\":1,\"icon\":1,\"name\":\"Corrected Ingredient\",\"count\":1}]";
            File.WriteAllLines(Path.Combine(dir, "recipes.jsonl"), new[] { RecipeLine(5, "Recipe Five", oldIngredients, at: 100) });
            File.WriteAllLines(partial, new[] { RecipeLine(5, "Recipe Five", corrected, at: 300) });
            gate = new FileStream(partial, FileMode.Open, FileAccess.Read, FileShare.None);                      // the fallback cannot be read right now
            try { File.ReadAllText(partial); gate.Dispose(); return; }                                          // not enforced on this platform: nothing to test
            catch (IOException) { }

            using var engine = new CollectorEngine(dir);
            engine.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(7, "Recipe Seven")));
            Assert.Equal(2, engine.FlushRecipes());                                                              // an unrelated save advances recipes.jsonl past the fallback's file time
            gate.Dispose();                                                                                      // readable again

            engine.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(8, "Recipe Eight")));
            Assert.Equal(3, engine.FlushRecipes());
            var lines = File.ReadAllLines(Path.Combine(dir, "recipes.jsonl"));
            Assert.Contains(lines, l => l.Contains("\"recipe_id\":5") && l.Contains("Corrected Ingredient") && !l.Contains("Old Ingredient"));   // its correction was captured later, so it wins
            Assert.False(File.Exists(partial));
        }
        finally { gate?.Dispose(); Directory.Delete(dir, true); }
    }

    [Fact]
    public void An_orphan_ingredient_list_that_gains_search_data_does_not_overwrite_a_newer_list_from_another_run()
    {
        var dir = TempFolder();
        try
        {
            File.WriteAllLines(Path.Combine(dir, "recipes.jsonl"), new[] { RecipeLine(74393, "Forlorn Wrist Armor (Sewing)") });
            using var a = new CollectorEngine(dir);
            using var b = new CollectorEngine(dir);
            a.OnApp(Pkt(RecipeFinder.KnownDetailsOpcode, Convert.FromHexString(RealWristArmorDetails), time: 1));      // A: ingredients only (the search was made earlier)
            Assert.Equal(1, a.FlushRecipes());
            b.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(74393, "Forlorn Wrist Armor (Sewing)", 510, 3, 16, 51977), time: 2));
            b.OnApp(Pkt(RecipeFinder.KnownDetailsOpcode, Details(74393, (1, 1, "Corrected Ingredient")), time: 2));    // B captures corrected ingredients later
            Assert.Equal(1, b.FlushRecipes());

            a.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(74393, "Forlorn Wrist Armor (Sewing)", 510, 3, 16, 51977), time: 3));   // A now sees the search reply
            Assert.Equal(1, a.FlushRecipes());
            var line = File.ReadAllLines(Path.Combine(dir, "recipes.jsonl")).Single();
            Assert.Contains("Corrected Ingredient", line);                  // A's own list (captured at 1) does not come back
            Assert.DoesNotContain("Sewing Needle", line);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void The_same_copies_of_a_recipe_give_the_same_result_wherever_they_were_saved()
    {
        // three copies of one recipe, each captured at a different time with different search data and ingredients
        string Copy(double at, int trivial, string ingredient) =>
            "{\"recipe_id\":5,\"name\":\"Recipe Five\",\"trivial\":" + trivial + ",\"component_count\":1,\"object_type\":0,\"container_item_id\":0,\"captured_at\":" + at
            + ",\"components_at\":" + at + ",\"components\":[{\"item_id\":1,\"icon\":1,\"name\":\"" + ingredient + "\",\"count\":1}]}";
        var copies = new[] { Copy(10, 100, "First"), Copy(30, 300, "Third"), Copy(20, 200, "Second") };

        var results = new HashSet<string>();
        int[][] arrangements = { new[] { 0, 1, 2 }, new[] { 0, 2, 1 }, new[] { 1, 0, 2 }, new[] { 1, 2, 0 }, new[] { 2, 0, 1 }, new[] { 2, 1, 0 } };
        foreach (var order in arrangements)
        {
            var dir = TempFolder();
            try
            {
                File.WriteAllLines(Path.Combine(dir, "recipes.jsonl"), new[] { copies[order[0]] });                       // in the main file
                File.WriteAllLines(Path.Combine(dir, "recipes.partial.jsonl"), new[] { copies[order[1]] });                // in a fallback
                File.WriteAllLines(Path.Combine(dir, "recipes.partial-other.jsonl"), new[] { copies[order[2]] });          // in another
                using var engine = new CollectorEngine(dir);
                engine.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(99, "Unrelated")));
                engine.FlushRecipes();
                var line = File.ReadAllLines(Path.Combine(dir, "recipes.jsonl")).Single(l => l.Contains("\"recipe_id\":5"));
                results.Add(line);
                Assert.Contains("\"trivial\":300", line);                                                                 // the latest capture wins, in every arrangement
                Assert.Contains("Third", line);
            }
            finally { Directory.Delete(dir, true); }
        }
        Assert.Single(results);                                                                                           // and the result is byte for byte the same
    }

    [Fact]
    public void A_damaged_fallback_file_is_copied_aside_before_it_is_deleted()
    {
        var dir = TempFolder();
        try
        {
            File.WriteAllLines(Path.Combine(dir, "recipes.partial.jsonl"), new[] { RecipeLine(20, "Good In Fallback"), "{ this fallback line is damaged" });
            using var engine = new CollectorEngine(dir);
            engine.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(21, "New Recipe")));
            Assert.Equal(2, engine.FlushRecipes());

            Assert.Contains("Good In Fallback", File.ReadAllText(Path.Combine(dir, "recipes.jsonl")));
            Assert.False(File.Exists(Path.Combine(dir, "recipes.partial.jsonl")));
            var copy = Directory.GetFiles(dir, "recipes.partial.jsonl.damaged-*").Single();
            Assert.Contains("this fallback line is damaged", File.ReadAllText(copy));                  // the damaged line is not lost
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_damaged_fallback_file_that_cannot_be_copied_aside_is_kept()
    {
        var dir = TempFolder();
        var partial = Path.Combine(dir, "recipes.partial.jsonl");
        try
        {
            File.WriteAllLines(partial, new[] { RecipeLine(20, "Good In Fallback"), "{ this fallback line is damaged" });
            var original = File.ReadAllText(partial);
            for (int i = -2; i <= 5; i++) File.WriteAllText(partial + ".damaged-" + DateTime.Now.AddSeconds(i).ToString("yyyyMMdd-HHmmss"), "taken");   // no copy can be made
            using var engine = new CollectorEngine(dir);          // the engine reads (and would copy) the fallback as it starts
            engine.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(21, "New Recipe")));
            Assert.Equal(2, engine.FlushRecipes());

            Assert.Contains("Good In Fallback", File.ReadAllText(Path.Combine(dir, "recipes.jsonl")));  // its good lines are still merged
            Assert.Equal(original, File.ReadAllText(partial));                                           // but the damaged file is not deleted
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_damaged_fallback_that_this_run_replaces_while_recipes_jsonl_is_unreadable_is_copied_aside()
    {
        var dir = TempFolder();
        var main = Path.Combine(dir, "recipes.jsonl");
        var partial = Path.Combine(dir, "recipes.partial.jsonl");
        FileStream? gate = null;
        try
        {
            File.WriteAllLines(main, new[] { RecipeLine(1, "Old Recipe") });
            File.WriteAllLines(partial, new[] { RecipeLine(20, "Good In Fallback"), "{ this fallback line is damaged" });
            gate = new FileStream(main, FileMode.Open, FileAccess.Read, FileShare.None);
            try { File.ReadAllText(main); gate.Dispose(); return; }                                          // not enforced on this platform: nothing to test
            catch (IOException) { }

            using var engine = new CollectorEngine(dir);
            engine.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(21, "New Recipe")));
            Assert.Equal(2, engine.FlushRecipes());                                                          // the fallback is replaced with the good lines + this run's

            var text = File.ReadAllText(partial);
            Assert.Contains("Good In Fallback", text);
            Assert.DoesNotContain("this fallback line is damaged", text);
            var copy = Directory.GetFiles(dir, "recipes.partial.jsonl.damaged-*").Single();
            Assert.Contains("this fallback line is damaged", File.ReadAllText(copy));                      // so the damaged line still exists somewhere
        }
        finally { gate?.Dispose(); Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_damaged_fallback_that_cannot_be_copied_aside_is_not_overwritten_a_unique_file_is_used()
    {
        var dir = TempFolder();
        var main = Path.Combine(dir, "recipes.jsonl");
        var partial = Path.Combine(dir, "recipes.partial.jsonl");
        FileStream? gate = null;
        try
        {
            File.WriteAllLines(main, new[] { RecipeLine(1, "Old Recipe") });
            File.WriteAllLines(partial, new[] { RecipeLine(20, "Good In Fallback"), "{ this fallback line is damaged" });
            var original = File.ReadAllText(partial);
            for (int i = -2; i <= 5; i++) File.WriteAllText(partial + ".damaged-" + DateTime.Now.AddSeconds(i).ToString("yyyyMMdd-HHmmss"), "taken");   // no copy can be made
            gate = new FileStream(main, FileMode.Open, FileAccess.Read, FileShare.None);
            try { File.ReadAllText(main); gate.Dispose(); return; }
            catch (IOException) { }

            using var engine = new CollectorEngine(dir);
            engine.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(21, "New Recipe")));
            Assert.Equal(2, engine.FlushRecipes());

            Assert.Equal(original, File.ReadAllText(partial));                                               // the damaged fallback is left untouched
            var own = Directory.GetFiles(dir, "recipes.partial-*.jsonl").Single();                           // this run wrote a file of its own
            var text = File.ReadAllText(own);
            Assert.Contains("Good In Fallback", text);
            Assert.Contains("New Recipe", text);
        }
        finally { gate?.Dispose(); Directory.Delete(dir, true); }
    }

    [Fact]
    public void A_save_waits_for_another_run_that_is_saving_and_reports_a_failure_if_it_never_finishes()
    {
        var dir = TempFolder();
        FileStream? gate = null;
        try
        {
            using var engine = new CollectorEngine(dir);
            engine.OnApp(Pkt(RecipeFinder.KnownReplyOpcode, Reply(10, "A Recipe")));
            gate = new FileStream(Path.Combine(dir, "recipes.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);   // another run, mid-save
            try { using var probe = new FileStream(Path.Combine(dir, "recipes.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None); gate!.Dispose(); return; }
            catch (IOException) { }

            Assert.Equal(0, engine.FlushRecipes());
            Assert.True(engine.RecipeWriteFailed);
            Assert.False(File.Exists(Path.Combine(dir, "recipes.jsonl")));
            gate!.Dispose();
            Assert.Equal(1, engine.FlushRecipes());          // the other run finished: the recipe is saved
            Assert.False(engine.RecipeWriteFailed);
        }
        finally { gate?.Dispose(); Directory.Delete(dir, true); }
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
