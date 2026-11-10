using System.Text;
using System.Text.Json;

namespace HIS.Portal.State;

internal sealed record JournalAppendResult(JournalRecord Record, IReadOnlyList<JournalRecord> Existing);

/// <summary>Append-only journal (design §6.4.3). A trailing half line is ignored and truncated on append.</summary>
internal static class JournalLog
{
    public static IReadOnlyList<JournalRecord> ReadAll(string path)
    {
        if (!File.Exists(path))
        {
            if (Directory.Exists(path))
            {
                throw new StateFailClosedException(
                    StateReasonCodes.JournalCorrupt,
                    $"Journal path '{path}' is a directory, not a file.");
            }

            return Array.Empty<JournalRecord>();
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new StateFailClosedException(
                StateReasonCodes.JournalCorrupt,
                $"Journal '{path}' cannot be read: {ex.Message}");
        }

        if (bytes.Length == 0)
        {
            return Array.Empty<JournalRecord>();
        }

        var end = bytes.Length;
        if (bytes[^1] != (byte)'\n')
        {
            var lastNewline = Array.LastIndexOf(bytes, (byte)'\n');
            end = lastNewline >= 0 ? lastNewline + 1 : 0;
        }

        if (end == 0)
        {
            // The whole file is an unfinished first record; ignore it until the next append
            // truncates the half-line and writes a complete record.
            return Array.Empty<JournalRecord>();
        }

        var text = Encoding.UTF8.GetString(bytes, 0, end);
        var lines = text.Split('\n');
        var records = new List<JournalRecord>(lines.Length);
        string? previousHash = null;
        long expectedSeq = 1;

        for (var lineIndex = 0; lineIndex < lines.Length; lineIndex++)
        {
            var line = lines[lineIndex];
            if (line.Length == 0)
            {
                // Only the empty segment after the final newline is legal.
                if (lineIndex == lines.Length - 1 && text.EndsWith('\n'))
                {
                    continue;
                }

                throw new StateFailClosedException(
                    StateReasonCodes.JournalCorrupt,
                    $"Journal '{path}' contains an empty record line at {lineIndex + 1}.");
            }
            JournalRecord record;
            try
            {
                record = CanonicalJson.ReadJournal(Encoding.UTF8.GetBytes(line));
            }
            catch (Exception ex) when (ex is StateFormatException or JsonException)
            {
                throw new StateFailClosedException(
                    StateReasonCodes.JournalCorrupt,
                    $"Journal '{path}' contains an invalid record: {ex.Message}");
            }

            var computed = CanonicalJson.ComputeJournalHash(record);
            if (!StateHash.FixedEquals(computed, record.RecordHash))
            {
                throw new StateFailClosedException(
                    StateReasonCodes.JournalCorrupt,
                    $"Journal '{path}' seq {record.Seq} has a recordHash mismatch.");
            }

            if (record.Seq != expectedSeq)
            {
                throw new StateFailClosedException(
                    StateReasonCodes.JournalCorrupt,
                    $"Journal '{path}' expected seq {expectedSeq}, found {record.Seq}.");
            }

            if (!string.Equals(record.PrevHash, previousHash, StringComparison.Ordinal))
            {
                throw new StateFailClosedException(
                    StateReasonCodes.JournalCorrupt,
                    $"Journal '{path}' seq {record.Seq} has a broken prevHash chain.");
            }

            records.Add(record);
            previousHash = record.RecordHash;
            expectedSeq++;
        }

        return records;
    }

    public static JournalAppendResult Append(
        string path,
        string txnId,
        string journalEvent,
        int fromGeneration,
        int toGeneration,
        string? candidateVersion,
        string? candidateHash,
        DateTime at)
    {
        if (!JournalEvents.IsAllowed(journalEvent))
        {
            throw new StateValidationException(
                StateReasonCodes.JournalEventInvalid,
                $"Journal event '{journalEvent}' is not part of the design's event set.");
        }

        if (string.IsNullOrWhiteSpace(txnId))
        {
            throw new StateValidationException(StateReasonCodes.SnapshotInvalid, "Journal txnId is empty.");
        }

        var existing = ReadAll(path);
        var previous = existing.Count == 0 ? null : existing[^1];
        var record = new JournalRecord
        {
            Seq = (previous?.Seq ?? 0) + 1,
            TxnId = txnId,
            Event = journalEvent,
            FromGeneration = fromGeneration,
            ToGeneration = toGeneration,
            CandidateVersion = candidateVersion,
            CandidateHash = candidateHash,
            At = at,
            PrevHash = previous?.RecordHash,
        };
        record = record with { RecordHash = CanonicalJson.ComputeJournalHash(record) };

        var payload = CanonicalJson.WriteJournal(record, includeHash: true);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        using var stream = new FileStream(
            path,
            FileMode.OpenOrCreate,
            FileAccess.ReadWrite,
            FileShare.Read,
            bufferSize: 4096,
            FileOptions.WriteThrough);

        // Ignore a trailing half line so the new record starts on a clean line.
        if (stream.Length > 0)
        {
            stream.Seek(-1, SeekOrigin.End);
            var previousByte = stream.ReadByte();
            if (previousByte != '\n')
            {
                var bytes = new byte[stream.Length];
                stream.Seek(0, SeekOrigin.Begin);
                _ = stream.Read(bytes, 0, bytes.Length);
                var lastNewline = Array.LastIndexOf(bytes, (byte)'\n');
                stream.SetLength(lastNewline >= 0 ? lastNewline + 1 : 0);
            }
        }

        stream.Seek(0, SeekOrigin.End);
        stream.Write(payload);
        stream.WriteByte((byte)'\n');
        stream.Flush(flushToDisk: true);
        return new JournalAppendResult(record, existing);
    }
}
