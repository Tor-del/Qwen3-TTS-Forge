using System.Buffers.Binary;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace QwenTtsStudio;

internal sealed class ProjectFiles(string path)
{
    static ProjectFiles() => SQLitePCL.raw.SetProvider(new SQLitePCL.SQLite3Provider_winsqlite3());

    private const int ApplicationId = 0x51334650;
    private const int MaxSegmentBytes = 32 * 1024 * 1024;
    private const string Schema = """
        CREATE TABLE manifest (id INTEGER PRIMARY KEY CHECK(id=1), json TEXT NOT NULL);
        CREATE TABLE segment (key TEXT PRIMARY KEY, seconds REAL NOT NULL, audio BLOB NOT NULL);
        CREATE TABLE voice (id TEXT PRIMARY KEY, json TEXT NOT NULL, audio BLOB NOT NULL);
        """;

    private SqliteConnection Open(bool create = false)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path, Mode = create ? SqliteOpenMode.ReadWriteCreate : SqliteOpenMode.ReadWrite,
            Pooling = false, DefaultTimeout = 2
        }.ToString());
        try
        {
            db.Open();
            using var pragma = db.CreateCommand();
            pragma.CommandText = "PRAGMA trusted_schema=OFF; PRAGMA synchronous=FULL; PRAGMA secure_delete=ON;";
            pragma.ExecuteNonQuery();
            pragma.CommandText = "PRAGMA application_id";
            var applicationId = Convert.ToInt32(pragma.ExecuteScalar());
            if (applicationId == 0 && create)
            {
                using var transaction = db.BeginTransaction();
                Execute(db, transaction, $"PRAGMA application_id={ApplicationId}; {Schema}");
                transaction.Commit();
            }
            else if (applicationId != ApplicationId) throw InvalidProject();
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    public ForgeProject Read()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT json FROM manifest WHERE id=1";
        if (command.ExecuteScalar() is not string json) throw InvalidProject();
        var project = ForgeProject.ReadManifest(json, out var migratedVersion);
        if (migratedVersion)
        {
            var ready = new HashSet<string>();
            command.CommandText = "SELECT key FROM segment WHERE seconds>0";
            using (var rows = command.ExecuteReader())
                while (rows.Read()) ready.Add(rows.GetString(0));
            project.KeepRecordedBoundaries(ready);
            using var transaction = db.BeginTransaction();
            Execute(db, transaction, "UPDATE manifest SET json=$json WHERE id=1", ("$json", JsonSerializer.Serialize(project)));
            transaction.Commit();
        }
        return project;
    }

    public bool Save(ForgeProject project, VoiceLibrary? library, IReadOnlyList<SavedVoice> localVoices, bool clearAudio = false)
    {
        using var db = Open(create: true);
        using var transaction = db.BeginTransaction();
        Execute(db, transaction, "INSERT OR REPLACE INTO manifest VALUES (1,$json)", ("$json", JsonSerializer.Serialize(project)));
        if (clearAudio) Execute(db, transaction, "DELETE FROM segment");
        var included = ReadVoiceIds(db, transaction);
        var changed = false;
        if (!project.IncludeVoices)
        {
            changed = included.Count > 0;
            if (changed) Execute(db, transaction, "DELETE FROM voice");
        }
        else
        {
            var assigned = project.Voices.Select(range => range.Voice).OfType<Guid>().ToHashSet();
            foreach (var id in included.Where(id => !assigned.Contains(id)))
            {
                Execute(db, transaction, "DELETE FROM voice WHERE id=$id", ("$id", id.ToString("N")));
                changed = true;
            }
            if (library is not null)
                foreach (var voice in localVoices.Where(voice => assigned.Contains(voice.Id)))
                {
                    if (included.Contains(voice.Id))
                    {
                        using var update = db.CreateCommand();
                        update.Transaction = transaction;
                        var metadata = JsonSerializer.Serialize(voice);
                        update.CommandText = "UPDATE voice SET json=$json WHERE id=$id AND json<>$json";
                        update.Parameters.AddWithValue("$id", voice.Id.ToString("N"));
                        update.Parameters.AddWithValue("$json", metadata);
                        changed |= update.ExecuteNonQuery() > 0;
                        continue;
                    }
                    var sample = library.SamplePath(voice);
                    if (!File.Exists(sample) || new FileInfo(sample).Length > VoiceLibrary.MaxSampleBytes) continue;
                    Execute(db, transaction, "INSERT INTO voice VALUES ($id,$json,$audio)",
                        ("$id", voice.Id.ToString("N")), ("$json", JsonSerializer.Serialize(voice)), ("$audio", File.ReadAllBytes(sample)));
                    changed = true;
                }
        }
        transaction.Commit();
        return changed;
    }

    private static HashSet<Guid> ReadVoiceIds(SqliteConnection db, SqliteTransaction transaction)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id FROM voice";
        using var reader = command.ExecuteReader();
        var ids = new HashSet<Guid>();
        while (reader.Read()) if (Guid.TryParseExact(reader.GetString(0), "N", out var id)) ids.Add(id);
        return ids;
    }

    public List<SavedVoice> Voices()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = $"SELECT id,json FROM voice WHERE length(audio) BETWEEN 1 AND {VoiceLibrary.MaxSampleBytes}";
        using var reader = command.ExecuteReader();
        var voices = new List<SavedVoice>();
        while (reader.Read())
        {
            var voice = JsonSerializer.Deserialize<SavedVoice>(reader.GetString(1));
            if (voice is not null && voice.Id.ToString("N") == reader.GetString(0) && !string.IsNullOrWhiteSpace(voice.Name) &&
                VoiceLibrary.AudioExtensions.Contains(voice.Extension, StringComparer.OrdinalIgnoreCase) && voice.SynthesisSettings.IsValid)
                voices.Add(voice);
        }
        return voices;
    }

    public Dictionary<string, double> Segments()
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = $"SELECT key,seconds FROM segment WHERE seconds>0 AND length(audio) BETWEEN 45 AND {MaxSegmentBytes}";
        using var reader = command.ExecuteReader();
        var ready = new Dictionary<string, double>();
        while (reader.Read()) ready[reader.GetString(0)] = reader.GetDouble(1);
        return ready;
    }

    public byte[] ReadSegment(string key) => ReadAudio(
        $"SELECT audio FROM segment WHERE key=$key AND length(audio) BETWEEN 45 AND {MaxSegmentBytes}", key);

    public byte[] ReadVoice(Guid id) => ReadAudio(
        $"SELECT audio FROM voice WHERE id=$key AND length(audio) BETWEEN 1 AND {VoiceLibrary.MaxSampleBytes}", id.ToString("N"));

    private byte[] ReadAudio(string sql, string key)
    {
        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("$key", key);
        return command.ExecuteScalar() as byte[] ?? throw InvalidProject();
    }

    public double AddSegment(string key, byte[] audio)
    {
        var seconds = WavDuration(audio);
        using var db = Open();
        using var transaction = db.BeginTransaction();
        Execute(db, transaction, "INSERT OR REPLACE INTO segment VALUES ($key,$seconds,$audio)",
            ("$key", key), ("$seconds", seconds), ("$audio", audio));
        transaction.Commit();
        return seconds;
    }

    public void ClearSegments()
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        Execute(db, transaction, "DELETE FROM segment");
        transaction.Commit();
    }

    private static double WavDuration(ReadOnlySpan<byte> wav)
    {
        if (wav.Length is < 45 or > MaxSegmentBytes || !wav[..4].SequenceEqual("RIFF"u8) || !wav[8..12].SequenceEqual("WAVE"u8))
            throw InvalidProject();
        uint byteRate = 0;
        uint dataLength = 0;
        for (var offset = 12; offset + 8 <= wav.Length;)
        {
            var length = BinaryPrimitives.ReadUInt32LittleEndian(wav[(offset + 4)..]);
            if (length > wav.Length - offset - 8) break;
            if (wav.Slice(offset, 4).SequenceEqual("fmt "u8) && length >= 16)
                byteRate = BinaryPrimitives.ReadUInt32LittleEndian(wav[(offset + 16)..]);
            if (wav.Slice(offset, 4).SequenceEqual("data"u8)) dataLength = length;
            offset += 8 + (int)length + ((int)length & 1);
            if (byteRate > 0 && dataLength > 0) return (double)dataLength / byteRate;
        }
        throw InvalidProject();
    }

    public static void Copy(string source, string destination) => AtomicFile(destination, stage => File.Copy(source, stage));

    public static bool IsLegacy(string path)
    {
        using var file = File.OpenRead(path);
        Span<byte> header = stackalloc byte[16];
        var count = file.ReadAtLeast(header, header.Length, false);
        if (count == 16 && header.SequenceEqual("SQLite format 3\0"u8)) return false;
        file.Position = 0;
        using var reader = new StreamReader(file, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        int next;
        do { next = reader.Read(); } while (next >= 0 && char.IsWhiteSpace((char)next));
        if (next != '{') throw InvalidProject();
        return true;
    }

    public static void Upgrade(string path)
    {
        var project = ForgeProject.ReadManifest(File.ReadAllText(path), out _);
        var originalParts = project.Parts(preferSentences: false);
        var cache = path + ".audio";
        project.NormalizeNewlines();
        var updatedParts = project.Parts(preferSentences: false).ToDictionary(part => part.Key);
        var keys = new Dictionary<string, int>();
        AtomicFile(path, stage =>
        {
            var database = new ProjectFiles(stage);
            database.Save(project, null, []);
            var ready = new HashSet<string>();
            foreach (var part in originalParts)
            {
                var existing = Path.Combine(cache, part.Key + ".wav");
                var text = part.Text.Replace("\r\n", "\n").Replace('\r', '\n');
                var settings = part.Settings;
                var hash = ForgeProject.Hash(FormattableString.Invariant($"{settings.Compact}|{settings.Language}|{settings.Speed:R}|{settings.Voice:N}|{text}"));
                var occurrence = keys.GetValueOrDefault(hash);
                keys[hash] = occurrence + 1;
                var key = $"{hash}-{occurrence}";
                if (!updatedParts.ContainsKey(key) || !File.Exists(existing) || new FileInfo(existing).Length > MaxSegmentBytes) continue;
                try
                {
                    database.AddSegment(key, File.ReadAllBytes(existing));
                    ready.Add(key);
                }
                catch (InvalidDataException) { }
            }
            project.KeepRecordedBoundaries(ready);
            database.Save(project, null, []);
        });
    }

    private static void AtomicFile(string path, Action<string> write)
    {
        var stage = path + $".{Guid.NewGuid():N}.tmp";
        try { write(stage); File.Move(stage, path, overwrite: true); }
        finally { File.Delete(stage); }
    }

    private static void Execute(SqliteConnection db, SqliteTransaction transaction, string sql,
        params (string Name, object Value)[] parameters)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters) command.Parameters.AddWithValue(name, value);
        command.ExecuteNonQuery();
    }

    private static InvalidDataException InvalidProject() => new(Localization.L("InvalidProject"));
}
