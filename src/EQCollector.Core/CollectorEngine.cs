using System.Text;
using System.Text.Json;

namespace EQCollector.Core;

/// <summary>
/// Feeds captured UDP packets through the session reader and the item and AA decoders, and writes what it finds:
///   items.jsonl  one line per distinct item (all 282 fields), appended as each is found. Items already in the file
///                from an earlier run are not written again;
///   aa.jsonl     one line per AA rank, with title, description and spell name when the client's files are loaded.
///                <see cref="FlushAa"/> merges this run's ranks into what the file already holds (the newer capture
///                wins for a rank both have), so a short or aborted run never shrinks a complete table. With
///                <see cref="AutoSaveAa"/> on (live capture) it runs by itself while ranks arrive, at most once per
///                <see cref="AutoSaveInterval"/>, because the whole file is rewritten each time.
/// Works the same for a capture file and for live traffic. A problem writing to the output folder is reported through
/// <see cref="Error"/> and stops the writing, but never throws into the capture.
/// </summary>
public sealed class CollectorEngine : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    private readonly EQStreamReader _reader;
    private readonly AaFinder _aa;
    private readonly RecipeFinder _recipes = new();
    private readonly Dictionary<uint, string> _recipesOnDisk = new();    // lines already in recipes.jsonl
    private bool _recipesDirty;
    private bool _recipesLoadFailed;
    private string _recipesFallbackName = "recipes.partial.jsonl";     // where this run's recipes go while recipes.jsonl cannot be read
    private HashSet<string> _partialsIncluded = new(StringComparer.OrdinalIgnoreCase);   // fallback files read inside the current save lock; deleted only once recipes.jsonl holds them
    private readonly HashSet<string> _partialsAnnounced = new(StringComparer.OrdinalIgnoreCase);   // fallback files already mentioned in the log
    private readonly Dictionary<uint, (string Meta, string Components)> _ownCommitted = new();       // this run's own record per recipe as last written (search data, ingredients), so a later save does not replay it over newer data
    private readonly Dictionary<uint, string> _orphanCommitted = new();    // the same for ingredient lists applied to recipes searched before capture started
    private bool _recipesDamaged;                        // recipes.jsonl held a line that is not valid JSON (dropped on the next write)
    private bool _recipesBackupMade;
    private long _recipesNextAutoSave;
    private readonly ClientStrings _strings;
    private readonly Dictionary<long, ItemRecord> _items = new();    // this run
    private readonly HashSet<long> _onDisk = new();                   // ids already in items.jsonl
    private readonly Action<string>? _log;
    private readonly Dictionary<(uint AaId, uint Rank), string> _aaOnDisk = new();   // lines already in aa.jsonl
    private bool _aaLoadFailed;                    // aa.jsonl could not be read completely: it must not be replaced
    private string _fallbackName = "aa.partial.jsonl";   // where this run's ranks go while aa.jsonl cannot be read
    private readonly List<string> _partialFiles = new();  // fallback files merged in; deleted once aa.jsonl has been written
    private bool _aaDamaged;                          // aa.jsonl held a line that is not valid JSON (it is dropped on the next write)
    private bool _aaBackupMade;
    private StreamWriter? _itemsFile;
    private bool _writingFailed;
    private bool _aaDirty;                         // ranks found since the file was last written
    private readonly List<IReadOnlyDictionary<string, object?>> _uploadItems = new();   // found since the last TakeUpload
    private bool _uploadAaChanged;
    private long _aaNextAutoSave;                  // Now() before which no automatic write is tried; 0 = no limit yet
    internal Func<long> Now = () => System.Diagnostics.Stopwatch.GetTimestamp();

    public string OutputFolder { get; }
    public long Packets { get; private set; }
    public long AppPackets { get; private set; }
    public int Sessions => _reader.SessionsSeen;
    public int ItemCount => _items.Count;

    /// <summary>Times an item record was found but dropped because its values are impossible (see <see cref="ItemSanity"/>);
    /// the same garbled record seen again counts again.</summary>
    public int GarbledItems => _garbledItems;
    private int _garbledItems;
    public int AaCount => _aa.Count;
    public ushort? AaOpcode => _aa.Opcode;
    public bool AaBit64 => _aa.Bit64;
    public int RecipeCount => _recipes.Count;
    public ushort? RecipeOpcode => _recipes.ReplyOpcode;
    public ushort? RecipeDetailsOpcode => _recipes.DetailsOpcode;

    /// <summary>Keep each new item (and the ranks' changes) for <see cref="TakeUpload"/>; set when uploading to the website.</summary>
    public bool CollectForUpload { get; set; }

    /// <summary>Write aa.jsonl while ranks arrive (used for live capture); a file run writes it once at the end.</summary>
    public bool AutoSaveAa { get; set; }

    /// <summary>The shortest time between two automatic writes of aa.jsonl.</summary>
    public TimeSpan AutoSaveInterval { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>How long to wait before trying again after an automatic write failed.</summary>
    public TimeSpan AutoSaveRetry { get; set; } = TimeSpan.FromSeconds(30);
    public IReadOnlyCollection<ItemRecord> Items => _items.Values;

    public event Action<ItemRecord>? ItemFound;
    public event Action<AaRecord>? AaFound;
    public event Action<RecipeRecord>? RecipeFound;

    /// <summary>Something went wrong that did not stop the capture (a file could not be written, a handler threw).</summary>
    public event Action<string>? Error;

    public CollectorEngine(string outputFolder, ClientStrings? strings = null, Action<string>? log = null, ushort? aaOpcode = null, bool aaBit64 = true, bool sessionsInProgress = true)
    {
        OutputFolder = outputFolder;
        Directory.CreateDirectory(outputFolder);
        _strings = strings ?? ClientStrings.Empty;
        _log = log;
        _aa = new AaFinder(aaOpcode, aaBit64);
        _reader = new EQStreamReader(OnApp) { OnCallbackError = ex => Report("A handler failed: " + ex.Message), AcceptSessionsInProgress = sessionsInProgress };
        LoadExistingItemIds();
        LoadExistingAa();
        LoadExistingRecipes();
    }

    private string ItemsPath => Path.Combine(OutputFolder, "items.jsonl");

    private void Report(string message)
    {
        _log?.Invoke(message);
        Error?.Invoke(message);
    }

    /// <summary>Reads the ranks already in aa.jsonl so a flush adds to them instead of replacing them.</summary>
    private void LoadExistingAa()
    {
        var path = Path.Combine(OutputFolder, "aa.jsonl");
        try
        {
            if (File.Exists(path))
            {
                var loaded = ReadAaLines(path, out int damaged);              // only kept when the whole file was read
                foreach (var (key, line) in loaded) _aaOnDisk[key] = line;
                _aaDamaged = damaged > 0;
                if (damaged > 0) Report($"{damaged:N0} damaged line(s) in aa.jsonl are left out; the original is copied to a .damaged file before it is rewritten.");
                if (_aaOnDisk.Count > 0) _log?.Invoke($"{_aaOnDisk.Count:N0} AA ranks are already in aa.jsonl; this run's ranks will be added to them.");
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A partial read must never be written back over the original, so aa.jsonl is left alone and this run's
            // ranks go to a fallback file instead.
            _aaLoadFailed = true;
            _aaOnDisk.Clear();
            try
            {
                // Fallback files left by earlier failed runs keep what they have: this run's ranks are added to them, never
                // written over them. (A fallback file that cannot be read makes this run write a file of its own.)
                foreach (var file in PartialFiles()) foreach (var (key, line) in ReadAaLines(file, out _)) _aaOnDisk[key] = line;
            }
            catch (Exception inner) when (inner is IOException or UnauthorizedAccessException)
            {
                _aaOnDisk.Clear();
                _fallbackName = $"aa.partial-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.jsonl";
            }

            Report("Could not read the existing aa.jsonl completely: " + ex.Message + ". It will not be replaced; this run's ranks are saved to " + _fallbackName + ".");
            return;
        }

        // aa.jsonl can be written again, so fallback files left by earlier runs are folded in (their ranks were captured later
        // than what aa.jsonl held then) and removed once aa.jsonl has been written.
        foreach (var file in PartialFiles())
        {
            try
            {
                var fromPartial = ReadAaLines(file, out _);
                foreach (var (key, line) in fromPartial) _aaOnDisk[key] = line;
                _partialFiles.Add(file);
                _log?.Invoke($"{fromPartial.Count:N0} AA ranks from an earlier {Path.GetFileName(file)} will be merged into aa.jsonl.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // left alone: it is merged next time
            }
        }
    }

    /// <summary>Every fallback file in the results folder (aa.partial.jsonl and the uniquely named ones), oldest first.</summary>
    private IEnumerable<string> PartialFiles() => Directory.EnumerateFiles(OutputFolder, "aa.partial*.jsonl").OrderBy(File.GetLastWriteTimeUtc).ToList();

    private static Dictionary<(uint AaId, uint Rank), string> ReadAaLines(string path, out int damaged)
    {
        damaged = 0;
        var loaded = new Dictionary<(uint AaId, uint Rank), string>();
        foreach (var line in File.ReadLines(path))
        {
            if (line.Length == 0) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind == JsonValueKind.Object
                    && root.TryGetProperty("aa_id", out var id) && id.TryGetUInt32(out var aaId)
                    && root.TryGetProperty("rank", out var rank) && rank.TryGetUInt32(out var r))
                    loaded[(aaId, r)] = line;
                else damaged++;
            }
            catch (JsonException)
            {
                damaged++;
            }
        }
        return loaded;
    }

    /// <summary>Reads the ids already in items.jsonl, so a second run (or a restart) does not write the same items again.</summary>
    private void LoadExistingItemIds()
    {
        if (!File.Exists(ItemsPath)) return;
        try
        {
            foreach (var line in File.ReadLines(ItemsPath))
            {
                if (line.Length == 0) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("id", out var id) && id.TryGetInt64(out var value)) _onDisk.Add(value);
                }
                catch (JsonException)
                {
                }
            }
            if (_onDisk.Count > 0) _log?.Invoke($"{_onDisk.Count:N0} items are already in items.jsonl and will not be written again.");
        }
        catch (IOException ex)
        {
            Report("Could not read the existing items.jsonl: " + ex.Message);
        }
    }

    public void Feed(UdpPacket p)
    {
        Packets++;
        _reader.Feed(p.SrcIp, p.DstIp, p.SrcPort, p.DstPort, p.Payload, p.Time);
    }

    internal void OnApp(AppPacket p)
    {
        AppPackets++;

        if (!p.ClientToServer && p.Data.Length > 200)
        {
            foreach (var found in ItemFinder.Find(p.Data))
            {
                if (_items.Count >= MaxItems)
                {
                    if (!_itemCapReported) { _itemCapReported = true; Report($"More than {MaxItems:N0} different items: no more are kept this run (a real capture holds a few thousand)."); }
                    continue;
                }
                if (ItemSanity.Problem(found.Item) is { } why)
                {
                    // The scan lined up on the wrong bytes: the record is noise, so it is neither kept nor uploaded.
                    if (++_garbledItems <= 3) Report($"Skipped a garbled item record ({why}).");
                    continue;
                }
                if (!_items.TryAdd(found.Item.Id, found.Item)) continue;
                if (!_onDisk.Contains(found.Item.Id) && AppendItem(found.Item)) _onDisk.Add(found.Item.Id);     // remembered as saved only once it was written
                if (CollectForUpload) _uploadItems.Add(ItemToDictionary(found.Item).ToDictionary(kv => kv.Key, kv => (object?)kv.Value));
                ItemFound?.Invoke(found.Item);
            }
        }

        bool hadOpcode = _aa.Opcode != null;
        int before = _aa.Count;
        var rank = _aa.OnPacket(p);
        if (_aa.Count != before) _aaDirty = true;     // the packets buffered while the AA opcode was unknown decode without returning a rank
        if (_aa.Count != before || rank != null) _uploadAaChanged = true;
        if (!hadOpcode && _aa.Opcode != null) _log?.Invoke($"AA packets found (application opcode 0x{_aa.Opcode:x})");
        if (rank != null)
        {
            _aaDirty = true;
            AaFound?.Invoke(rank);
        }
        bool hadRecipeType = _recipes.ReplyOpcode != null;
        int orphansBefore = _recipes.OrphanDetails.Count;
        int detailsBefore = _recipes.DetailsAccepted;
        var recipe = _recipes.OnPacket(p);
        if (_recipes.OrphanDetails.Count != orphansBefore || _recipes.DetailsAccepted != detailsBefore) _recipesDirty = true;      // ingredients of a recipe searched before capture started, new or replaced
        if (!hadRecipeType && _recipes.ReplyOpcode != null) _log?.Invoke($"Recipe packets found (application opcode 0x{_recipes.ReplyOpcode:x})");
        if (recipe != null)
        {
            _recipesDirty = true;
            RecipeFound?.Invoke(recipe);
        }
        MaybeAutoSaveAa();
    }

    internal void MarkAaChanged() => _aaDirty = true;

    /// <summary>
    /// What the capture found since the last call, for the website upload: the new items, and all AA ranks when any rank
    /// changed (null otherwise). Items already in items.jsonl from an earlier run are not included here, so a restart does
    /// not re-queue them -- <see cref="CollectorUploader.UploadFolderAsync"/> covers those.
    /// </summary>
    public UploadBatch TakeUpload()
    {
        var items = new List<IReadOnlyDictionary<string, object?>>(_uploadItems);
        _uploadItems.Clear();
        List<IReadOnlyDictionary<string, object?>>? aa = null;
        if (_uploadAaChanged)
        {
            _uploadAaChanged = false;
            aa = _aa.Records.Select(r => (IReadOnlyDictionary<string, object?>)AaToDictionary(r)).ToList();
        }
        return new UploadBatch(items, aa);
    }

    /// <summary>Saves aa.jsonl when ranks have arrived since the last write and the interval has passed. Called for every
    /// packet and by the caller's own timer (so the end of a burst is written even when the game goes quiet); the caller
    /// must not call it while a packet is being fed.</summary>
    public void MaybeAutoSaveAa()
    {
        MaybeAutoSaveRecipes();
        if (!AutoSaveAa || !_aaDirty) return;
        long now = Now();
        if (now < _aaNextAutoSave) return;
        // A failed write (FlushAa reported why) is retried after AutoSaveRetry, not on every packet: a file that is briefly
        // locked recovers, and a permanent problem is not logged hundreds of times.
        if (FlushAa() == 0) _aaNextAutoSave = now + (long)(AutoSaveRetry.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
    }

    private const int MaxItems = 500_000;
    private bool _itemCapReported;

    /// <summary>Appends one item to items.jsonl; false when it was not written.</summary>
    private bool AppendItem(ItemRecord item)
    {
        if (_writingFailed) return false;
        string line;
        try
        {
            line = JsonSerializer.Serialize(ItemToDictionary(item), JsonOptions);        // first: a record that cannot be serialised (NaN) is skipped, not half-written
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NotSupportedException)
        {
            Report($"Item {item.Id} could not be saved ({ex.Message}); skipped.");
            return false;
        }

        try
        {
            if (_itemsFile == null)
            {
                bool needsNewline = false;
                if (File.Exists(ItemsPath) && new FileInfo(ItemsPath).Length > 0)
                {
                    using var probe = new FileStream(ItemsPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    probe.Seek(-1, SeekOrigin.End);
                    needsNewline = probe.ReadByte() != '\n';                               // an earlier run was cut off mid-line: do not glue this record to it
                }
                _itemsFile = new StreamWriter(ItemsPath, append: true, new UTF8Encoding(false)) { AutoFlush = true };
                if (needsNewline) _itemsFile.Write('\n');
            }
            _itemsFile.WriteLine(line);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ObjectDisposedException)
        {
            _writingFailed = true;
            Report($"Cannot write {ItemsPath}: {ex.Message}. Items are still counted but no longer saved.");
            return false;
        }
    }

    public static Dictionary<string, object> ItemToDictionary(ItemRecord item)
    {
        var d = new Dictionary<string, object>();
        for (int i = 0; i < ItemDecoder.Columns.Length; i++) d.TryAdd(ItemDecoder.Columns[i], item.Values[i]);
        return d;
    }

    public Dictionary<string, object?> AaToDictionary(AaRecord r)
    {
        _strings.Titles.TryGetValue(r.TitleSid, out var title);
        _strings.Descriptions.TryGetValue(r.DescSid, out var desc);
        string? spell = r.SpellId > 0 && _strings.Spells.TryGetValue(r.SpellId, out var sn) ? sn : null;
        return new Dictionary<string, object?>
        {
            ["rank_id"] = r.RankId, ["aa_id"] = r.AaId, ["rank"] = r.Rank, ["max_rank"] = r.MaxRank,
            ["title_sid"] = r.TitleSid, ["desc_sid"] = r.DescSid, ["title"] = title,
            ["description"] = desc?.Replace("<br><br>", "\n").Replace("<br>", "\n"),
            ["cost"] = r.Cost, ["total_cost"] = r.TotalCost, ["req_level"] = r.ReqLevel,
            ["req_skills"] = r.ReqSkills, ["req_ranks"] = r.ReqRanks,
            ["type"] = r.Type, ["type_name"] = r.Type < AaDecoder.Types.Length ? AaDecoder.Types[r.Type] : null,
            ["category"] = r.Category, ["category_name"] = AaDecoder.Categories.GetValueOrDefault(r.Category),
            ["expansion"] = r.Expansion, ["expansion2"] = r.Expansion2,
            ["spell_id"] = r.SpellId, ["spell_name"] = spell,
            ["timer_id"] = r.TimerId, ["reuse_seconds"] = r.ReuseSeconds,
            ["class_mask"] = r.ClassMask, ["classes"] = AaDecoder.ClassesFromMask(r.ClassMask),
            ["prev_desc_sid"] = r.PrevDescSid, ["next_desc_sid"] = r.NextDescSid,
            ["slots"] = r.Slots.Select(s => new Dictionary<string, object> { ["slot"] = s.Slot, ["spa"] = s.Spa, ["base1"] = s.Base1, ["base2"] = s.Base2 }).ToList(),
        };
    }

    /// <summary>
    /// Writes aa.jsonl: the ranks already in the file plus this run's (this run's win for a rank both have). Nothing is
    /// written when there is nothing at all, and the swap is atomic, so the file is never emptied or half-written.
    /// Returns how many ranks the file holds (0 when it could not be written).
    /// </summary>
    public int FlushAa()
    {
        var path = Path.Combine(OutputFolder, _aaLoadFailed ? _fallbackName : "aa.jsonl");
        var temp = path + ".tmp";

        var merged = new Dictionary<(uint AaId, uint Rank), string>(_aaOnDisk);
        foreach (var r in _aa.Records) merged[(r.AaId, r.Rank)] = JsonSerializer.Serialize(AaToDictionary(r), JsonOptions);
        if (merged.Count == 0) return 0;

        try
        {
            using (var w = new StreamWriter(temp, false, new UTF8Encoding(false)))
            {
                foreach (var key in merged.Keys.OrderBy(k => k.AaId).ThenBy(k => k.Rank)) w.WriteLine(merged[key]);
            }
            if (_aaDamaged && !_aaBackupMade && !_aaLoadFailed && File.Exists(path))
            {
                try { File.Copy(path, path + $".damaged-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: false); }       // the lines that are about to be dropped
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* not worth stopping the save */ }
                _aaBackupMade = true;
            }
            File.Move(temp, path, overwrite: true);
            if (!_aaLoadFailed)
            {
                foreach (var file in _partialFiles.ToList())
                {
                    try { File.Delete(file); _partialFiles.Remove(file); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* merged again next time */ }
                }
            }
            foreach (var (key, line) in merged) _aaOnDisk[key] = line;
            _aaDirty = false;
            _aaNextAutoSave = Now() + (long)(AutoSaveInterval.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
            return merged.Count;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Report($"Cannot write {path}: {ex.Message}");
            try { File.Delete(temp); } catch (Exception) { /* the temporary file is only a leftover */ }
            return 0;
        }
    }

    private string RecipesPath => Path.Combine(OutputFolder, "recipes.jsonl");

    /// <summary>Reads the recipes already in recipes.jsonl so a flush adds to them instead of replacing them.</summary>
    private void LoadExistingRecipes()
    {
        if (!File.Exists(RecipesPath))
        {
            FoldInRecipePartialFiles();          // a fallback left by an earlier run is kept even if recipes.jsonl is gone
            return;
        }
        try
        {
            var loaded = ReadRecipeLines(RecipesPath, out int damaged);          // only kept when the whole file was read
            foreach (var (id, line) in loaded) _recipesOnDisk[id] = line;
            _recipesDamaged = damaged > 0;
            if (damaged > 0) Report($"{damaged:N0} damaged line(s) in recipes.jsonl are left out; the original is copied to a .damaged file before it is rewritten.");
            if (_recipesOnDisk.Count > 0) _log?.Invoke($"{_recipesOnDisk.Count:N0} recipes are already in recipes.jsonl; this run's recipes will be added to them.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A partial read must never be written back over the original, so recipes.jsonl is left alone and this run's
            // recipes go to a fallback file instead.
            _recipesLoadFailed = true;
            _recipesOnDisk.Clear();
            try
            {
                // Fallback files left by earlier failed runs keep what they have: this run's recipes are added to them, never
                // written over them. (A fallback file that cannot be read makes this run write a file of its own.)
                foreach (var file in RecipePartialFiles()) foreach (var (id, line) in ReadRecipeLines(file, out _)) _recipesOnDisk[id] = MergeRecipeLines(_recipesOnDisk.GetValueOrDefault(id), line);
            }
            catch (Exception inner) when (inner is IOException or UnauthorizedAccessException)
            {
                _recipesOnDisk.Clear();
                _recipesFallbackName = $"recipes.partial-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.jsonl";
            }
            Report("Could not read the existing recipes.jsonl: " + ex.Message + ". It will not be replaced; this run's recipes are saved to " + _recipesFallbackName + ".");
            return;
        }

        FoldInRecipePartialFiles();              // recipes.jsonl can be written again: fallback files from earlier runs are folded in
    }

    /// <summary>Folds recipes from fallback files left by earlier runs (or by another run, inside the save lock) into what is on disk.
    /// Only a file that was read in full is remembered, and only those are deleted once recipes.jsonl holds them.</summary>
    private void FoldInRecipePartialFiles()
    {
        _partialsIncluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Fallback files, oldest first.
        var read = new List<(string File, Dictionary<uint, string> Lines)>();
        IEnumerable<string> files;
        try
        {
            files = RecipePartialFiles();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return;          // the folder cannot be listed now: nothing is folded in and nothing is deleted
        }
        foreach (var file in files)
        {
            try
            {
                var lines = ReadRecipeLines(file, out _);
                read.Add((file, lines));
                if (_partialsIncluded.Add(file) && _partialsAnnounced.Add(file)) _log?.Invoke($"{lines.Count:N0} recipes from {Path.GetFileName(file)} will be merged into recipes.jsonl.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // left alone and not deleted: it is merged next time
            }
        }

        // Whichever was written last wins. A fallback file written after recipes.jsonl last changed holds captures recipes.jsonl has
        // never seen (made while it could not be read), so its records replace the main file's, keeping ingredients the newer record
        // lacks. One written before it is a leftover that was already merged and survived a failed delete (the save that merged it
        // wrote recipes.jsonl afterwards), and must not roll back later saves: it only fills in what recipes.jsonl does not have.
        DateTime mainWritten;
        try { mainWritten = File.Exists(RecipesPath) ? File.GetLastWriteTimeUtc(RecipesPath) : DateTime.MinValue; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { mainWritten = DateTime.MaxValue; }      // cannot tell: the main file wins
        foreach (var (file, lines) in read)
        {
            bool newerThanMain;
            try { newerThanMain = File.GetLastWriteTimeUtc(file) > mainWritten; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { newerThanMain = false; }
            foreach (var (id, line) in lines)
            {
                if (!_recipesOnDisk.TryGetValue(id, out var current)) _recipesOnDisk[id] = line;
                else _recipesOnDisk[id] = newerThanMain ? MergeRecipeLines(current, line) : MergeRecipeLines(line, current);
            }
        }
    }

    /// <summary>Every recipe fallback file in the results folder (recipes.partial.jsonl and the uniquely named ones), oldest first.</summary>
    private IEnumerable<string> RecipePartialFiles() => Directory.EnumerateFiles(OutputFolder, "recipes.partial*.jsonl").OrderBy(File.GetLastWriteTimeUtc).ToList();

    /// <summary>The valid recipe lines of a file, by recipe id. Throws when the file cannot be read, so a partial read is never used.</summary>
    private static Dictionary<uint, string> ReadRecipeLines(string path, out int damaged)
    {
        damaged = 0;
        var loaded = new Dictionary<uint, string>();
        foreach (var line in File.ReadLines(path))
        {
            if (line.Length == 0) continue;
            try
            {
                using var doc = JsonDocument.Parse(line);
                // Valid JSON is not enough: TryGetUInt32 throws for a string or null, which would stop the whole run from starting.
                if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("recipe_id", out var id)
                    && id.ValueKind == JsonValueKind.Number && id.TryGetUInt32(out var value)) loaded[value] = line;
                else damaged++;
            }
            catch (JsonException)
            {
                damaged++;
            }
        }
        return loaded;
    }

    /// <summary>The newer line for a recipe, keeping the ingredients of the older one when the newer line has none.</summary>
    private static string MergeRecipeLines(string? older, string newer)
    {
        if (older == null) return newer;
        try
        {
            using var newDoc = JsonDocument.Parse(newer);
            if (newDoc.RootElement.TryGetProperty("components", out var mine) && mine.ValueKind == JsonValueKind.Array && mine.GetArrayLength() > 0) return newer;
            using var oldDoc = JsonDocument.Parse(older);
            if (!oldDoc.RootElement.TryGetProperty("components", out var theirs) || theirs.ValueKind != JsonValueKind.Array || theirs.GetArrayLength() == 0) return newer;
            var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(newer)!;
            dict["components"] = JsonSerializer.Deserialize<object>(theirs.GetRawText());
            return JsonSerializer.Serialize(dict, JsonOptions);
        }
        catch (JsonException)
        {
            return newer;
        }
    }

    /// <summary>Ingredient lists seen for recipes whose search reply was not seen this run (the search was made before capture
    /// started), applied to the recipe's line already on disk. Only those not already written by this run are returned, each with
    /// a signature of the ingredient list so it can be marked as written after a successful save.</summary>
    private Dictionary<uint, (string Line, string Signature)> OrphanDetailUpdates()
    {
        var updates = new Dictionary<uint, (string, string)>();
        foreach (var (id, parts) in _recipes.OrphanDetails)
        {
            if (parts.Count == 0 || !_recipesOnDisk.TryGetValue(id, out var line)) continue;
            try
            {
                var components = parts.Select(c => new Dictionary<string, object> { ["item_id"] = c.ItemId, ["icon"] = c.Icon, ["name"] = c.Name, ["count"] = c.Count }).ToList();
                var signature = JsonSerializer.Serialize(components, JsonOptions);
                if (_orphanCommitted.TryGetValue(id, out var written) && written == signature) continue;      // already saved by this run
                var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(line)!;
                dict["components"] = components;
                updates[id] = (JsonSerializer.Serialize(dict, JsonOptions), signature);
            }
            catch (JsonException)
            {
            }
        }
        return updates;
    }

    /// <summary>A recipe's search data and its ingredient list as separate signatures, so a change to one can be saved without rewriting the other.</summary>
    private static (string Meta, string Components) OwnSignature(RecipeRecord r)
    {
        var dict = RecipeToDictionary(r);
        var components = dict["components"];
        dict.Remove("components");
        return (JsonSerializer.Serialize(dict, JsonOptions), JsonSerializer.Serialize(components, JsonOptions));
    }

    public static Dictionary<string, object?> RecipeToDictionary(RecipeRecord r) => new()
    {
        ["recipe_id"] = r.RecipeId, ["name"] = r.Name, ["trivial"] = r.Trivial, ["component_count"] = r.ComponentCount,
        ["object_type"] = r.ObjectType, ["container_item_id"] = r.SomeId,
        ["components"] = r.Components.Select(c => new Dictionary<string, object> { ["item_id"] = c.ItemId, ["icon"] = c.Icon, ["name"] = c.Name, ["count"] = c.Count }).ToList(),
    };

    /// <summary>Saves recipes.jsonl when recipes have arrived since the last write and the interval has passed.</summary>
    private void MaybeAutoSaveRecipes()
    {
        if (!AutoSaveAa || !_recipesDirty) return;
        long now = Now();
        if (now < _recipesNextAutoSave) return;
        if (FlushRecipes() == 0) _recipesNextAutoSave = now + (long)(AutoSaveRetry.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
    }

    /// <summary>
    /// Writes recipes.jsonl: the recipes already in the file plus this run's (this run's win for a recipe both have, except
    /// that ingredients already on file are kept when this run did not see them). The swap is atomic. Returns how many
    /// recipes the file holds (0 when nothing was written).
    /// </summary>
    public int FlushRecipes()
    {
        lock (_recipesGate)          // the capture thread's autosave and the stop/save button must not write at the same time
        {
            if (_recipes.Count == 0 && _recipes.OrphanDetails.Count == 0) return 0;      // nothing found this run: the file stays exactly as it is

            // Another run (the window and a --file import, or two imports) may share this results folder. Saves are serialised
            // with a lock file, and the current recipes.jsonl is re-read inside the lock, so a recipe another run saved after this
            // one started is kept and not replaced by this run's older snapshot.
            using var gate = OpenResultsLock();
            if (gate == null)
            {
                RecipeWriteFailed = true;
                Report("Cannot save recipes: another run is saving to this folder right now. They are saved again at the next save or when this run stops.");
                return 0;
            }
            if (!RefreshRecipesFromDisk())
            {
                RecipeWriteFailed = true;
                return 0;      // recipes.jsonl cannot be read right now: it is left exactly as it is
            }

            // A recipes.jsonl that held damaged lines is copied aside before it is rewritten without them. If that copy cannot be
            // made, the original is NOT replaced (its damaged lines would be lost for good): this save goes to the fallback file,
            // and the fallback files are re-read first, because another run may have switched to the same one.
            if (!_recipesLoadFailed && _recipesDamaged && !_recipesBackupMade && File.Exists(RecipesPath))
            {
                try
                {
                    File.Copy(RecipesPath, RecipesPath + $".damaged-{DateTime.Now:yyyyMMdd-HHmmss}", overwrite: false);
                    _recipesBackupMade = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    _recipesLoadFailed = true;           // from now on this run writes the fallback file only
                    Report($"Could not copy the damaged recipes.jsonl aside ({ex.Message}); it will not be replaced. This run's recipes are saved to {_recipesFallbackName}.");
                    if (!RefreshRecipesFromFallbackFiles())
                    {
                        RecipeWriteFailed = true;
                        return 0;
                    }
                }
            }

            // Only what this run has not written yet is applied on top of the current file. A record this run already saved is not
            // replayed: another run may have saved newer data for the same recipe since, and that must win.
            var orphanUpdates = OrphanDetailUpdates();
            var pendingOwn = new Dictionary<uint, (string Meta, string Components, bool ComponentsOnly, bool MetaOnly)>();
            foreach (var r in _recipes.Records)
            {
                var (meta, comps) = OwnSignature(r);
                if (_ownCommitted.TryGetValue(r.RecipeId, out var written))
                {
                    if (written.Meta == meta && written.Components == comps) continue;
                    // Only the ingredients changed since this run saved the recipe: apply just those to the row as it is now, so search
                    // data another run saved in between (a correction) is not rewritten with this run's older copy.
                    // ...and the other way round: when only the search data changed, the ingredients now on file are kept.
                    pendingOwn[r.RecipeId] = (meta, comps, written.Meta == meta, written.Components == comps);
                    continue;
                }
                pendingOwn[r.RecipeId] = (meta, comps, false, false);
            }
            bool foldedFallbacks = !_recipesLoadFailed && _partialsIncluded.Count > 0;      // recipes.jsonl is to take over what they hold
            if (pendingOwn.Count == 0 && orphanUpdates.Count == 0 && !foldedFallbacks)
            {
                // Ingredient lists whose recipe is on file only in an unreadable recipes.jsonl cannot be applied yet. That is not "nothing
                // to save": they stay pending and the save is reported as failed. (With a readable folder and no matching recipe they
                // are skipped, because there is no name or trivial to write the recipe with.)
                if (HasUnappliedIngredients())
                {
                    RecipeWriteFailed = true;
                    Report("Cannot apply the ingredients found: the recipes they belong to are in recipes.jsonl, which cannot be read right now. They are saved at the next save if it can be read by then.");
                    return 0;
                }
                _recipesDirty = false;                 // everything this run found is already in the file
                RecipeWriteFailed = false;
                return _recipesOnDisk.Count;
            }

            var merged = new Dictionary<uint, string>(_recipesOnDisk);
            foreach (var (id, update) in orphanUpdates) merged[id] = update.Line;      // ingredients of recipes searched before capture started
            foreach (var r in _recipes.Records)
            {
                if (!pendingOwn.TryGetValue(r.RecipeId, out var pending)) continue;
                if (pending.ComponentsOnly && r.Components.Count > 0 && merged.TryGetValue(r.RecipeId, out var currentRow))
                {
                    try
                    {
                        var row = JsonSerializer.Deserialize<Dictionary<string, object?>>(currentRow)!;
                        row["components"] = RecipeToDictionary(r)["components"];
                        merged[r.RecipeId] = JsonSerializer.Serialize(row, JsonOptions);
                        continue;
                    }
                    catch (JsonException)
                    {
                        // the row on file cannot be edited: fall through and write this run's whole record
                    }
                }
                var dict = RecipeToDictionary(r);
                if ((r.Components.Count == 0 || pending.MetaOnly) && merged.TryGetValue(r.RecipeId, out var oldLine))
                {
                    try
                    {
                        using var doc = JsonDocument.Parse(oldLine);
                        if (doc.RootElement.TryGetProperty("components", out var comps) && comps.ValueKind == JsonValueKind.Array && comps.GetArrayLength() > 0) dict["components"] = JsonSerializer.Deserialize<object>(comps.GetRawText());
                    }
                    catch (JsonException)
                    {
                    }
                }
                merged[r.RecipeId] = JsonSerializer.Serialize(dict, JsonOptions);
            }
            if (merged.Count == 0) return 0;

            var path = Path.Combine(OutputFolder, _recipesLoadFailed ? _recipesFallbackName : "recipes.jsonl");
            try
            {
                var temp = path + ".tmp";
                try
                {
                    using (var w = new StreamWriter(temp, false, new UTF8Encoding(false)))
                    {
                        foreach (var key in merged.Keys.OrderBy(k => k)) w.WriteLine(merged[key]);
                    }
                    File.Move(temp, path, overwrite: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    try { File.Delete(temp); } catch (Exception) { /* the temporary file is only a leftover */ }
                    throw;
                }

                foreach (var (key, line) in merged) _recipesOnDisk[key] = line;
                foreach (var (id, own) in pendingOwn) _ownCommitted[id] = (own.Meta, own.Components);     // written: not replayed by later saves
                foreach (var (id, update) in orphanUpdates) _orphanCommitted[id] = update.Signature;
                if (!_recipesLoadFailed)
                {
                    // Deleted only if it was read in full inside this save lock, so what another run wrote there is never dropped.
                    foreach (var file in _partialsIncluded.ToList())
                    {
                        try { File.Delete(file); _partialsIncluded.Remove(file); }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* merged again next time, and recipes.jsonl wins over it */ }
                    }
                }
                _recipesNextAutoSave = Now() + (long)(AutoSaveInterval.TotalSeconds * System.Diagnostics.Stopwatch.Frequency);
                if (HasUnappliedIngredients())
                {
                    // What was written is safe, but ingredients found this run could not be applied (their recipes are on file only in the
                    // unreadable recipes.jsonl). They stay pending, so the next save retries them and a command-line run does not report success.
                    _recipesDirty = true;
                    RecipeWriteFailed = true;
                    Report("Some ingredients found could not be saved yet: their recipes are in recipes.jsonl, which cannot be read right now. They are saved at the next save if it can be read by then.");
                    return merged.Count;
                }
                _recipesDirty = false;
                RecipeWriteFailed = false;
                return merged.Count;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                RecipeWriteFailed = true;
                Report($"Cannot write {path}: {ex.Message}");
                return 0;
            }
        }
    }

    /// <summary>Ingredient lists found for recipes that are on file only in a recipes.jsonl that cannot be read right now, so they have
    /// nowhere to be applied yet. With a readable folder and no matching recipe they are simply skipped (there is no name or trivial to write).</summary>
    private bool HasUnappliedIngredients() =>
        _recipesLoadFailed && _recipes.OrphanDetails.Any(o => o.Value.Count > 0 && !_orphanCommitted.ContainsKey(o.Key) && !_recipesOnDisk.ContainsKey(o.Key));

    /// <summary>True when the last attempt to save recipes failed (as opposed to there being nothing to save). A command-line run uses it for its exit code.</summary>
    public bool RecipeWriteFailed { get; private set; }

    /// <summary>True while recipes found are waiting to be saved (for tests and the autosave).</summary>
    internal bool RecipesDirty => _recipesDirty;

    private readonly object _recipesGate = new();

    /// <summary>An exclusive lock on this results folder's recipe file, shared with other runs; null when it cannot be had after a short wait.</summary>
    private FileStream? OpenResultsLock()
    {
        var path = Path.Combine(OutputFolder, "recipes.lock");
        for (int attempt = 0; attempt < 20; attempt++)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException)
            {
                Thread.Sleep(100);          // another run is saving: it only holds the lock for the length of a write
            }
            catch (UnauthorizedAccessException)
            {
                return null;
            }
        }
        return null;
    }

    /// <summary>While recipes.jsonl cannot be read, every run saves to a fallback file. Two runs that started together share one, so the
    /// fallback files are re-read inside the save lock too and what another run saved there is kept. False when one cannot be read now.</summary>
    private bool RefreshRecipesFromFallbackFiles()
    {
        try
        {
            var own = Path.GetFullPath(Path.Combine(OutputFolder, _recipesFallbackName));
            foreach (var file in RecipePartialFiles())              // oldest first: a newer fallback wins, ingredients are kept
            {
                Dictionary<uint, string> lines;
                try
                {
                    lines = ReadRecipeLines(file, out _);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A fallback file this run is NOT going to write can simply be left out: it stays as it is. The one it is going to
                    // replace must be read, or what another run saved there would be lost, so then the save waits and is retried.
                    if (string.Equals(Path.GetFullPath(file), own, StringComparison.OrdinalIgnoreCase))
                    {
                        Report("Cannot read the fallback recipe file to merge with it: " + ex.Message + ". It is left as it is and saved again next time.");
                        return false;
                    }
                    continue;
                }
                foreach (var (id, line) in lines)
                    _recipesOnDisk[id] = MergeRecipeLines(_recipesOnDisk.GetValueOrDefault(id), line);
            }
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Report("Cannot list the fallback recipe files: " + ex.Message + ". Saved again next time.");
            return false;
        }
    }

    /// <summary>Re-reads recipes.jsonl inside the save lock so that what another run saved since this one started is kept, and folds
    /// in the fallback files as they are now. A run that could not read recipes.jsonl at startup tries it again here: if it can be
    /// read now, the run saves to it again. False when the files cannot be read right now.</summary>
    private bool RefreshRecipesFromDisk()
    {
        var path = RecipesPath;
        Dictionary<uint, string>? fresh = null;
        int damaged = 0;
        if (File.Exists(path))
        {
            try
            {
                fresh = ReadRecipeLines(path, out damaged);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (_recipesLoadFailed) return RefreshRecipesFromFallbackFiles();      // still unreadable: keep using the fallback
                Report("Cannot read the current recipes.jsonl to merge with it: " + ex.Message + ". It is left as it is and saved again next time.");
                return false;
            }
        }

        if (_recipesLoadFailed)
        {
            _recipesLoadFailed = false;            // recipes.jsonl can be read now (or is gone): this run saves to it again
            _log?.Invoke("recipes.jsonl can be read again; recipes are saved to it.");
        }
        // The disk view is rebuilt from the files as they are now, inside the lock. Nothing is carried over from startup: a copy of a
        // fallback file read then must not be mistaken for recipes.jsonl data, and what this run saved is in the files already.
        _recipesOnDisk.Clear();
        if (fresh != null)
        {
            foreach (var (id, line) in fresh) _recipesOnDisk[id] = line;
            if (damaged > 0) _recipesDamaged = true;
        }
        FoldInRecipePartialFiles();          // as they are now, under the lock: another run may have added to them since startup
        return true;
    }

    public void Close()
    {
        try
        {
            _itemsFile?.Dispose();
        }
        catch (IOException)
        {
        }
        _itemsFile = null;
    }

    public void Dispose() => Close();

    /// <summary>
    /// Runs a whole capture file through the engine. The AA packet type (and slot width) is looked for first, in a quick
    /// pass that stops as soon as it is found, so the second pass can decode AAs as they arrive, including those before
    /// the first sign of it.
    /// </summary>
    public static CollectorEngine ProcessFile(string capturePath, string outputFolder, ClientStrings? strings = null,
        Action<string>? log = null, Action<long>? progress = null, CancellationToken cancel = default)
    {
        ushort? opcode = null;
        bool bit64 = true;
        {
            var finder = new AaFinder();
            var probe = new EQStreamReader(p => finder.OnPacket(p)) { AcceptSessionsInProgress = true };
            foreach (var udp in PcapReader.ReadUdp(capturePath))
            {
                cancel.ThrowIfCancellationRequested();
                probe.Feed(udp.SrcIp, udp.DstIp, udp.SrcPort, udp.DstPort, udp.Payload, udp.Time);
                if (finder.Opcode != null) break;
            }
            opcode = finder.Opcode;
            bit64 = finder.Bit64;
            log?.Invoke(opcode != null ? $"AA packet type: 0x{opcode:x} ({(bit64 ? "64" : "32")}-bit slots)" : "no AA packets in this capture");
        }

        var engine = new CollectorEngine(outputFolder, strings, log, opcode, bit64);
        try
        {
            foreach (var udp in PcapReader.ReadUdp(capturePath, pos =>
                log?.Invoke($"WARNING: the capture file is damaged or cut short at byte {pos:N0}; these results cover only what came before that point.")))
            {
                cancel.ThrowIfCancellationRequested();
                engine.Feed(udp);
                if (engine.Packets % 20000 == 0) progress?.Invoke(engine.Packets);
            }
            engine.FlushAa();
            engine.FlushRecipes();
            engine.Close();
            return engine;
        }
        catch
        {
            engine.FlushAa();
            engine.FlushRecipes();           // keep what was found before the run was cancelled or failed
            engine.Dispose();                // and release items.jsonl
            throw;
        }
    }
}
