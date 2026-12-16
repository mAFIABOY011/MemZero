using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;

namespace MemZero.Services;

public enum StartupApprovalState
{
    EnabledDefault,
    EnabledExplicit,
    Disabled,
    UnknownStub
}

public sealed record StartupJournalEntry(
    string Key,
    string Scope,
    string? PriorBlobBase64,
    bool? PriorTaskEnabled,
    DateTime RecordedUtc);

public static class StartupApprovedCodec
{
    private static readonly string JournalPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        "MemZero",
        "startup_journal.json");

    public static (StartupApprovalState State, DateTime? ChangedUtc) Decode(byte[]? raw)
    {
        if (raw == null || raw.Length == 0)
            return (StartupApprovalState.EnabledDefault, null);

        if (raw.Length < 12)
            return (StartupApprovalState.UnknownStub, null);

        byte flag = raw[0];
        long fileTime = BinaryPrimitives.ReadInt64LittleEndian(raw.AsSpan(4, 8));
        DateTime? stamp = null;
        if (fileTime > 0)
        {
            try { stamp = DateTime.FromFileTimeUtc(fileTime); } catch { }
        }

        return flag switch
        {
            0x02 => (StartupApprovalState.EnabledExplicit, stamp),
            0x03 => (StartupApprovalState.Disabled, stamp),
            _ => (StartupApprovalState.UnknownStub, stamp)
        };
    }

    public static byte[] Encode(bool enable)
    {
        byte[] blob = new byte[12];
        if (enable)
        {
            blob[0] = 0x02;
        }
        else
        {
            blob[0] = 0x03;
            BinaryPrimitives.WriteInt64LittleEndian(blob.AsSpan(4, 8), DateTime.UtcNow.ToFileTimeUtc());
        }
        return blob;
    }

    public static Dictionary<string, StartupJournalEntry> LoadJournal()
    {
        try
        {
            if (!File.Exists(JournalPath))
                return new Dictionary<string, StartupJournalEntry>(StringComparer.OrdinalIgnoreCase);

            string json = File.ReadAllText(JournalPath);
            var list = JsonSerializer.Deserialize<List<StartupJournalEntry>>(json);
            var map = new Dictionary<string, StartupJournalEntry>(StringComparer.OrdinalIgnoreCase);
            if (list != null)
            {
                foreach (var entry in list)
                    map[entry.Key] = entry;
            }
            return map;
        }
        catch
        {
            return new Dictionary<string, StartupJournalEntry>(StringComparer.OrdinalIgnoreCase);
        }
    }

    public static void SaveJournal(Dictionary<string, StartupJournalEntry> map)
    {
        try
        {
            string? dir = Path.GetDirectoryName(JournalPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            string json = JsonSerializer.Serialize(new List<StartupJournalEntry>(map.Values),
                new JsonSerializerOptions { WriteIndented = true });
            string tmp = JournalPath + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, JournalPath, overwrite: true);
        }
        catch { }
    }

    public static void SnapshotPriorBlob(string key, string scope, byte[]? priorBlob)
    {
        var map = LoadJournal();
        if (map.ContainsKey(key)) return;
        string? b64 = priorBlob != null ? Convert.ToBase64String(priorBlob) : null;
        map[key] = new StartupJournalEntry(key, scope, b64, null, DateTime.UtcNow);
        SaveJournal(map);
    }

    public static void SnapshotPriorTaskState(string key, string scope, bool priorEnabled)
    {
        var map = LoadJournal();
        if (map.ContainsKey(key)) return;
        map[key] = new StartupJournalEntry(key, scope, null, priorEnabled, DateTime.UtcNow);
        SaveJournal(map);
    }

    public static bool TryPopJournalEntry(string key, out StartupJournalEntry? entry)
    {
        var map = LoadJournal();
        if (map.TryGetValue(key, out entry))
        {
            map.Remove(key);
            SaveJournal(map);
            return true;
        }
        entry = null;
        return false;
    }
}
