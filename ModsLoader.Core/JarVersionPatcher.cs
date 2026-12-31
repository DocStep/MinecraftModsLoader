using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ModsLoader.Core;

public sealed class PatchRecord
{
    public string File { get; set; } = "";
    public string OriginalSha1 { get; set; } = "";
    public string PatchedSha1 { get; set; } = "";
    public string TargetMcVersion { get; set; } = "";
    public string SourceJar { get; set; } = "";
    public string BackupFile { get; set; } = "";
    public string TimestampUtc { get; set; } = "";
    public List<string> ChangedEntries { get; set; } = new();
}

public sealed class PatchResult
{
    public string JarPath { get; set; } = "";
    public string BackupPath { get; set; } = "";
    public PatchRecord Record { get; set; } = new();
    public List<string> Changes { get; set; } = new();
}

public sealed class TrackerAuditResult
{
    public List<string> Warnings { get; } = new();
    public List<string> Recovered { get; } = new();
    public bool Changed { get; set; }
}

public static class JarVersionPatcher
{
    public const string MarkerEntry = "META-INF/modloader-patch.json";

    private static readonly JsonSerializerOptions JsonOut = new() { WriteIndented = true };
    private static readonly object TrackerLock = new();

    public static string TrackerPath(string clientRoot) =>
        Path.Combine(clientRoot, "modified_mods", "tracker.json");

    public static string BackupPathFor(string clientRoot, PatchRecord record)
    {
        var name = string.IsNullOrWhiteSpace(record.BackupFile) ? record.File : record.BackupFile;
        return Path.Combine(clientRoot, "modified_mods", "originals", name);
    }

    public static List<PatchRecord> LoadTracker(string clientRoot)
    {
        lock (TrackerLock)
            return LoadTrackerCore(clientRoot, out _);
    }

    private static List<PatchRecord> LoadTrackerCore(string clientRoot, out string? error)
    {
        error = null;
        var path = TrackerPath(clientRoot);
        try
        {
            if (!File.Exists(path)) return new List<PatchRecord>();
            var text = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(text)) return new List<PatchRecord>();
            var records = JsonSerializer.Deserialize<List<PatchRecord>>(text);
            if (records == null)
            {
                error = "file is empty or null";
                return new List<PatchRecord>();
            }
            records.RemoveAll(r => r == null || string.IsNullOrWhiteSpace(r.File));
            return records;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return new List<PatchRecord>();
        }
    }

    public static void SaveTracker(string clientRoot, List<PatchRecord> records)
    {
        lock (TrackerLock)
        {
            var path = TrackerPath(clientRoot);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(records, JsonOut));
            File.Move(temp, path, overwrite: true);
        }
    }

    private static bool SamePath(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b)) return false;
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private static string UniqueBackupName(string fileName, string jarFull, string backupDir)
    {
        var hash = Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(jarFull)))[..8];
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var ext = Path.GetExtension(fileName);
        var candidate = $"{stem}~{hash}{ext}";
        var i = 2;
        while (File.Exists(Path.Combine(backupDir, candidate)))
            candidate = $"{stem}~{hash}-{i++}{ext}";
        return candidate;
    }

    private static void BackupCorruptTracker(string trackerPath)
    {
        try
        {
            if (!File.Exists(trackerPath)) return;
            var backup = trackerPath + ".corrupt";
            File.Copy(trackerPath, backup, overwrite: true);
        }
        catch { }
    }

    public static PatchRecord? ReadMarker(string jarPath)
    {
        try
        {
            if (!File.Exists(jarPath)) return null;
            using var stream = File.OpenRead(jarPath);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            var entry = zip.GetEntry(MarkerEntry);
            if (entry == null) return null;
            return ReadMarkerEntry(entry);
        }
        catch
        {
            return null;
        }
    }

    private static PatchRecord? ReadMarkerEntry(ZipArchiveEntry entry)
    {
        using var entryStream = entry.Open();
        return JsonSerializer.Deserialize<PatchRecord>(entryStream);
    }

    public static bool HasMarker(string jarPath)
    {
        try
        {
            if (!File.Exists(jarPath)) return false;
            using var stream = File.OpenRead(jarPath);
            using var zip = new ZipArchive(stream, ZipArchiveMode.Read);
            return zip.GetEntry(MarkerEntry) != null;
        }
        catch
        {
            return false;
        }
    }

    public static TrackerAuditResult AuditTracker(string clientRoot, Action<string>? log = null)
    {
        var result = new TrackerAuditResult();
        if (string.IsNullOrWhiteSpace(clientRoot)) return result;
        lock (TrackerLock)
        {
            var trackerPath = TrackerPath(clientRoot);
            var tracker = LoadTrackerCore(clientRoot, out var trackerError);
            if (trackerError != null)
            {
                BackupCorruptTracker(trackerPath);
                result.Warnings.Add($"! Tracker file modified_mods/tracker.json is unreadable ({trackerError}) - backed up to tracker.json.corrupt, checking jar markers");
            }

            var originalsDir = Path.Combine(clientRoot, "modified_mods", "originals");
            var modsDir = Path.Combine(clientRoot, "mods");
            string defaultBackupPath(string name) => Path.Combine(originalsDir, name);
            var scanned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (Directory.Exists(modsDir))
            {
                foreach (var jar in Directory.GetFiles(modsDir, "*.jar", SearchOption.AllDirectories))
                {
                    var jarFull = Path.GetFullPath(jar);
                    scanned.Add(jarFull);
                    var fileName = Path.GetFileName(jar);
                    var marker = ReadMarker(jar);
                    var record = tracker.FirstOrDefault(r => SamePath(r.SourceJar, jarFull))
                                 ?? tracker.FirstOrDefault(r =>
                                     r.File.Equals(fileName, StringComparison.OrdinalIgnoreCase) &&
                                     (string.IsNullOrWhiteSpace(r.SourceJar) || !File.Exists(r.SourceJar)));
                    if (marker != null)
                    {
                        var actualSha = ModrinthClient.FileSha1(jar);
                        if (record == null)
                        {
                            var backupPath = defaultBackupPath(fileName);
                            var recovered = new PatchRecord
                            {
                                File = fileName,
                                OriginalSha1 = File.Exists(backupPath) ? ModrinthClient.FileSha1(backupPath) : marker.OriginalSha1,
                                PatchedSha1 = actualSha,
                                TargetMcVersion = marker.TargetMcVersion,
                                SourceJar = jarFull,
                                BackupFile = File.Exists(backupPath) ? fileName : marker.BackupFile,
                                TimestampUtc = string.IsNullOrWhiteSpace(marker.TimestampUtc) ? DateTime.UtcNow.ToString("o") : marker.TimestampUtc,
                                ChangedEntries = marker.ChangedEntries ?? new List<string>()
                            };
                            tracker.Add(recovered);
                            record = recovered;
                            result.Changed = true;
                            result.Recovered.Add(fileName);
                            result.Warnings.Add($"! Rebuilt mod '{fileName}' was not in tracker - recovered and tracked for MC {recovered.TargetMcVersion}");
                        }
                        else
                        {
                            if (string.IsNullOrWhiteSpace(record.SourceJar))
                            {
                                record.SourceJar = jarFull;
                                result.Changed = true;
                            }
                            var changed = false;
                            if (!actualSha.Equals(record.PatchedSha1, StringComparison.OrdinalIgnoreCase))
                            {
                                var oldSha = ShortSha(record.PatchedSha1);
                                record.PatchedSha1 = actualSha;
                                result.Changed = true;
                                changed = true;
                            }
                            if (!string.IsNullOrWhiteSpace(marker.TargetMcVersion) &&
                                !string.Equals(record.TargetMcVersion, marker.TargetMcVersion, StringComparison.OrdinalIgnoreCase))
                            {
                                var oldMc = string.IsNullOrWhiteSpace(record.TargetMcVersion) ? "?" : record.TargetMcVersion;
                                record.TargetMcVersion = marker.TargetMcVersion;
                                result.Changed = true;
                                result.Warnings.Add($"! Rebuilt mod '{fileName}' target MC changed outside ModsLoader ({oldMc} -> {record.TargetMcVersion}) - tracker re-synced");
                            }
                            if (string.IsNullOrWhiteSpace(record.TargetMcVersion))
                                record.TargetMcVersion = marker.TargetMcVersion;
                            if (string.IsNullOrWhiteSpace(record.OriginalSha1) && !string.IsNullOrWhiteSpace(marker.OriginalSha1))
                            {
                                record.OriginalSha1 = marker.OriginalSha1;
                                result.Changed = true;
                            }
                            if (changed && !result.Warnings.Any(w => w.Contains($"Rebuilt mod '{fileName}'")))
                                result.Warnings.Add($"! Rebuilt mod '{fileName}' changed outside ModsLoader - tracker re-synced for MC {record.TargetMcVersion}");
                        }
                        if (!File.Exists(BackupPathFor(clientRoot, record)))
                            result.Warnings.Add($"! Backup missing for rebuilt mod: {fileName}");
                    }
                    else if (record != null)
                    {
                        result.Warnings.Add($"! Tracked rebuilt mod '{fileName}' is in mods but has no patch marker - verify modified_mods/tracker.json");
                    }
                }
            }

            foreach (var record in tracker)
            {
                if (string.IsNullOrWhiteSpace(record.SourceJar)) continue;
                if (!File.Exists(record.SourceJar)) continue;
                var sourceFull = Path.GetFullPath(record.SourceJar);
                if (scanned.Contains(sourceFull)) continue;
                var marker = ReadMarker(sourceFull);
                if (marker == null)
                {
                    result.Warnings.Add($"! Tracked rebuilt mod '{record.File}' at {record.SourceJar} has no patch marker - verify modified_mods/tracker.json");
                    continue;
                }
                var actualSha = ModrinthClient.FileSha1(sourceFull);
                if (!actualSha.Equals(record.PatchedSha1, StringComparison.OrdinalIgnoreCase))
                {
                    var oldSha = ShortSha(record.PatchedSha1);
                    record.PatchedSha1 = actualSha;
                    if (!string.IsNullOrWhiteSpace(marker.TargetMcVersion))
                        record.TargetMcVersion = marker.TargetMcVersion;
                    result.Changed = true;
                    result.Warnings.Add($"! Rebuilt mod '{record.File}' changed outside ModsLoader ({oldSha} -> {ShortSha(actualSha)}) - tracker re-synced for MC {record.TargetMcVersion}");
                }
            }

            foreach (var record in tracker)
            {
                if (string.IsNullOrWhiteSpace(record.File)) continue;
                var recordJar = string.IsNullOrWhiteSpace(record.SourceJar)
                    ? Path.Combine(modsDir, record.File)
                    : record.SourceJar;
                if (!File.Exists(recordJar))
                    result.Warnings.Add($"! Tracked rebuilt mod missing: {record.File} (MC {record.TargetMcVersion})");
                var backup = BackupPathFor(clientRoot, record);
                if (!File.Exists(backup))
                {
                    var warning = $"! Backup missing for rebuilt mod: {record.File}";
                    if (!result.Warnings.Contains(warning)) result.Warnings.Add(warning);
                }
            }

            if (Directory.Exists(originalsDir))
            {
                foreach (var backup in Directory.GetFiles(originalsDir))
                {
                    var backupFull = Path.GetFullPath(backup);
                    if (tracker.Any(r => SamePath(BackupPathFor(clientRoot, r), backupFull))) continue;
                    var name = Path.GetFileName(backup);
                    result.Warnings.Add($"! Original backup found without tracker entry: {name} - tracker may be incomplete (backup kept)");
                }
            }

            if (result.Changed) SaveTracker(clientRoot, tracker);
            foreach (var warning in result.Warnings) log?.Invoke(warning);
            return result;
        }
    }

    private static string ShortSha(string sha) => string.IsNullOrEmpty(sha) ? "?" : sha.Length <= 8 ? sha : sha[..8];

    public static PatchResult Patch(string jarPath, string clientRoot, string newMcVersion)
    {
        if (!File.Exists(jarPath)) throw new FileNotFoundException("Jar not found", jarPath);
        if (string.IsNullOrWhiteSpace(newMcVersion)) throw new ArgumentException("Target Minecraft version is required");
        newMcVersion = newMcVersion.Trim();
        clientRoot = string.IsNullOrWhiteSpace(clientRoot) ? Environment.CurrentDirectory : clientRoot;

        var changes = new List<string>();
        var tempOut = jarPath + ".patch.tmp";
        var changedEntries = new List<string>();
        var inputHasMarker = false;
        PatchRecord? inputMarker = null;
        string? originalSha1 = null;
        var fileName = Path.GetFileName(jarPath);
        var jarFull = Path.GetFullPath(jarPath);
        var backupPath = Path.Combine(clientRoot, "modified_mods", "originals", fileName);
        var backupName = fileName;
        try
        {
            using (var sourceStream = new FileStream(jarPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var sourceZip = new ZipArchive(sourceStream, ZipArchiveMode.Read))
            using (var outStream = new FileStream(tempOut, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            using (var outZip = new ZipArchive(outStream, ZipArchiveMode.Create))
            {
                foreach (var entry in sourceZip.Entries)
                {
                    if (entry.FullName.Equals(MarkerEntry, StringComparison.OrdinalIgnoreCase))
                    {
                        inputHasMarker = true;
                        try { inputMarker = ReadMarkerEntry(entry); }
                        catch { inputMarker = null; }
                        continue;
                    }
                    if (entry.FullName.EndsWith("/")) continue;

                    byte[]? replaced = null;
                    var name = entry.FullName;
                    if (name.Equals("fabric.mod.json", StringComparison.OrdinalIgnoreCase))
                        replaced = PatchFabricJson(entry, newMcVersion, changes, changedEntries, name);
                    else if (name.Equals("quilt.mod.json", StringComparison.OrdinalIgnoreCase))
                        replaced = PatchQuiltJson(entry, newMcVersion, changes, changedEntries, name);
                    else if (name.Equals("META-INF/mods.toml", StringComparison.OrdinalIgnoreCase) ||
                             name.Equals("META-INF/neoforge.mods.toml", StringComparison.OrdinalIgnoreCase))
                        replaced = PatchToml(entry, newMcVersion, changes, changedEntries, name);
                    else if (name.Equals("mcmod.info", StringComparison.OrdinalIgnoreCase) ||
                             name.Equals("litemod.json", StringComparison.OrdinalIgnoreCase))
                        replaced = PatchLegacyJson(entry, newMcVersion, changes, changedEntries, name);

                    var target = outZip.CreateEntry(name, CompressionLevel.Optimal);
                    using var targetStream = target.Open();
                    if (replaced != null)
                    {
                        targetStream.Write(replaced);
                    }
                    else
                    {
                        using var input = entry.Open();
                        input.CopyTo(targetStream);
                    }
                }

                if (changedEntries.Count == 0)
                    throw new InvalidOperationException("No supported version metadata found (fabric.mod.json, quilt.mod.json, mods.toml, mcmod.info, litemod.json)");

                var backupDir = Path.Combine(clientRoot, "modified_mods", "originals");
                Directory.CreateDirectory(backupDir);
                lock (TrackerLock)
                {
                    var currentTracker = LoadTrackerCore(clientRoot, out _);
                    var existingSame = currentTracker.FirstOrDefault(r => SamePath(r.SourceJar, jarFull));
                    if (inputHasMarker)
                    {
                        backupName = !string.IsNullOrWhiteSpace(existingSame?.BackupFile) ? existingSame!.BackupFile
                            : !string.IsNullOrWhiteSpace(inputMarker?.BackupFile) ? inputMarker!.BackupFile
                            : fileName;
                        backupPath = Path.Combine(backupDir, backupName);
                        originalSha1 = File.Exists(backupPath) ? ModrinthClient.FileSha1(backupPath) : inputMarker?.OriginalSha1 ?? "";
                    }
                    else
                    {
                        backupName = fileName;
                        var defaultPath = Path.Combine(backupDir, fileName);
                        var occupied = currentTracker.Any(r => !SamePath(r.SourceJar, jarFull) &&
                            SamePath(BackupPathFor(clientRoot, r), defaultPath));
                        if (occupied || (existingSame == null && File.Exists(defaultPath)))
                            backupName = UniqueBackupName(fileName, jarFull, backupDir);
                        backupPath = Path.Combine(backupDir, backupName);
                        File.Copy(jarPath, backupPath, overwrite: true);
                        originalSha1 = ModrinthClient.FileSha1(backupPath);
                    }
                }

                var record = new PatchRecord
                {
                    File = fileName,
                    OriginalSha1 = originalSha1,
                    TargetMcVersion = newMcVersion,
                    SourceJar = jarFull,
                    BackupFile = backupName,
                    TimestampUtc = DateTime.UtcNow.ToString("o"),
                    ChangedEntries = new List<string>(changedEntries)
                };

                var marker = outZip.CreateEntry(MarkerEntry, CompressionLevel.Optimal);
                using (var markerStream = marker.Open())
                using (var writer = new StreamWriter(markerStream, new UTF8Encoding(false)))
                    writer.Write(JsonSerializer.Serialize(record, JsonOut));
            }

            lock (TrackerLock)
            {
                File.Move(tempOut, jarPath, overwrite: true);
                var patchedSha1 = ModrinthClient.FileSha1(jarPath);
                var tracker = LoadTrackerCore(clientRoot, out _);
                tracker.RemoveAll(r => SamePath(r.SourceJar, jarFull) ||
                                       (r.File.Equals(fileName, StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(r.SourceJar)));
                var finalRecord = new PatchRecord
                {
                    File = fileName,
                    OriginalSha1 = originalSha1 ?? "",
                    PatchedSha1 = patchedSha1,
                    TargetMcVersion = newMcVersion,
                    SourceJar = jarFull,
                    BackupFile = backupName,
                    TimestampUtc = DateTime.UtcNow.ToString("o"),
                    ChangedEntries = new List<string>(changedEntries)
                };
                tracker.Add(finalRecord);
                SaveTracker(clientRoot, tracker);

                return new PatchResult
                {
                    JarPath = jarPath,
                    BackupPath = backupPath,
                    Record = finalRecord,
                    Changes = changes
                };
            }
        }
        catch
        {
            if (File.Exists(tempOut)) File.Delete(tempOut);
            throw;
        }
    }

    private static string? ReadEntryText(ZipArchiveEntry entry)
    {
        using var stream = entry.Open();
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static byte[]? PatchFabricJson(ZipArchiveEntry entry, string mc, List<string> changes, List<string> changedEntries, string name)
    {
        var text = ReadEntryText(entry);
        if (text == null) return null;
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
        }
        catch { return null; }
        if (node is not JsonObject root || root["depends"] is not JsonObject depends) return null;
        if (!depends.ContainsKey("minecraft")) return null;
        var oldValue = depends["minecraft"]?.ToJsonString() ?? "null";
        depends["minecraft"] = mc;
        changes.Add($"{name}: depends.minecraft {oldValue} -> \"{mc}\"");
        changedEntries.Add(name);
        return Encoding.UTF8.GetBytes(root.ToJsonString(JsonOut));
    }

    private static byte[]? PatchQuiltJson(ZipArchiveEntry entry, string mc, List<string> changes, List<string> changedEntries, string name)
    {
        var text = ReadEntryText(entry);
        if (text == null) return null;
        JsonNode? node;
        try
        {
            node = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
        }
        catch { return null; }
        if (node is not JsonObject root || root["quilt_loader"] is not JsonObject loader) return null;
        if (loader["depends"] is not JsonArray depends) return null;
        var changed = false;
        foreach (var item in depends)
        {
            if (item is not JsonObject dep) continue;
            if (!string.Equals(dep["id"]?.GetValue<string>(), "minecraft", StringComparison.OrdinalIgnoreCase)) continue;
            var oldValue = dep["versions"]?.ToJsonString() ?? "null";
            dep["versions"] = mc;
            changes.Add($"{name}: depends.minecraft {oldValue} -> \"{mc}\"");
            changed = true;
        }
        if (!changed) return null;
        changedEntries.Add(name);
        return Encoding.UTF8.GetBytes(root.ToJsonString(JsonOut));
    }

    private static byte[]? PatchToml(ZipArchiveEntry entry, string mc, List<string> changes, List<string> changedEntries, string name)
    {
        var text = ReadEntryText(entry);
        if (text == null) return null;
        var blockPattern = new Regex(@"(?ms)^\s*\[\[dependencies[^\]]*\]\].*?(?=^\s*\[\[|\z)");
        var changed = false;
        var result = blockPattern.Replace(text, block =>
        {
            if (!Regex.IsMatch(block.Value, @"modId\s*=\s*""minecraft""", RegexOptions.IgnoreCase)) return block.Value;
            var updated = Regex.Replace(block.Value, @"(versionRange\s*=\s*"")[^""]*("")", $"$1[{mc}]$2", RegexOptions.IgnoreCase);
            if (updated != block.Value)
            {
                changes.Add($"{name}: minecraft versionRange -> \"[{mc}]\"");
                changed = true;
            }
            return updated;
        });
        if (!changed) return null;
        changedEntries.Add(name);
        return Encoding.UTF8.GetBytes(result);
    }

    private static byte[]? PatchLegacyJson(ZipArchiveEntry entry, string mc, List<string> changes, List<string> changedEntries, string name)
    {
        var text = ReadEntryText(entry);
        if (text == null) return null;
        try
        {
            var node = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions
            {
                CommentHandling = JsonCommentHandling.Skip,
                AllowTrailingCommas = true
            });
            var changed = false;
            Visit(node);
            bool Visit(JsonNode? current)
            {
                if (current is JsonObject obj)
                {
                    if (obj["mcversion"] is JsonValue)
                    {
                        var oldValue = obj["mcversion"]?.ToJsonString();
                        obj["mcversion"] = mc;
                        changes.Add($"{name}: mcversion {oldValue} -> \"{mc}\"");
                        changed = true;
                    }
                    foreach (var pair in obj) Visit(pair.Value);
                }
                else if (current is JsonArray array)
                {
                    foreach (var item in array) Visit(item);
                }
                return changed;
            }
            if (!changed) return null;
            changedEntries.Add(name);
            return Encoding.UTF8.GetBytes(node!.ToJsonString(JsonOut));
        }
        catch { return null; }
    }
}
