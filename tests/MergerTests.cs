using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using MergeTxt;

internal static class MergerTests
{
    private static readonly CancellationToken Token = CancellationToken.None;
    private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
    private static int checks;

    private static void Check(bool value, string reason)
    {
        if (!value) throw new Exception(reason);
        Console.WriteLine("OK  " + reason);
        checks++;
    }

    private static void Refused(Action action, string reason)
    {
        try { action(); }
        catch (IOException) { Check(true, reason); return; }
        throw new Exception(reason);
    }

    private static void Write(Merger merger, Batch batch, string path, CancellationToken token)
    {
        using (var pending = merger.Prepare(batch, merger.CheckDestination(path), token))
            pending.Commit(token);
    }

    [STAThread]
    private static int Main(string[] args)
    {
        if (args.Length != 0)
        {
            try { ChildPublisher(Guid.ParseExact(args[0], "N").ToString("N")); return 0; }
            catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        }
        string root = Path.Combine(Path.GetTempPath(), "MergeTxt-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            Run(root);
            PartialReplacement(root);
            Cancellation(root);
            ProgressCounts(root);
            ProgressBytes(root);
            StreamingBoundaries(root);
            ConcurrentSave(false);
            ConcurrentSave(true);
            ChangedDestination(root);
            HistoryProtection(root);
            OutputFailures(root);
            LargeFile(root);
            WindowTests.Run(root, Check);
            if (Environment.GetEnvironmentVariable("MERGETXT_BENCHMARK") == "1")
            {
                Benchmark(root, "small", 1000, 1);
                Benchmark(root, "large", 1, 256 * 1024);
                if (Environment.GetEnvironmentVariable("MERGETXT_STRESS") == "1")
                {
                    Benchmark(root, "fallback", 1, 32 * 1024);
                    Benchmark(root, "multi", 4, 256 * 1024);
                    RepeatSaves(root);
                }
            }
            Console.WriteLine("Passed {0} checks.", checks);
            return 0;
        }
        catch (Exception e) { Console.Error.WriteLine(e); return 1; }
        finally { Directory.Delete(root, true); }
    }

    // The first process pauses at the last checkpoint before moving/replacing.
    // Only named events control ordering. Timeouts are safeguards against hangs.
    private static void ChildPublisher(string id)
    {
        string root = Path.Combine(Path.GetTempPath(), "MergeTxt-race-" + id);
        using (var ready = EventWaitHandle.OpenExisting("MergeTxt-ready-" + id))
        using (var release = EventWaitHandle.OpenExisting("MergeTxt-release-" + id))
        {
            var history = new OutputHistory(Path.Combine(root, "records"), step => {
                if (step != SaveStep.Committing) return;
                ready.Set();
                if (!release.WaitOne(15000)) throw new TimeoutException("Publisher was not released");
            });
            var merger = new Merger(history);
            Write(merger, merger.Scan(Path.Combine(root, "winner"), Token), Path.Combine(root, "out.txt"), Token);
        }
    }

    private static void ConcurrentSave(bool replace)
    {
        string id = Guid.NewGuid().ToString("N");
        string root = Path.Combine(Path.GetTempPath(), "MergeTxt-race-" + id);
        Directory.CreateDirectory(root);
        try
        {
            string first = Directory.CreateDirectory(Path.Combine(root, "winner")).FullName;
            string second = Directory.CreateDirectory(Path.Combine(root, "second")).FullName;
            string output = Path.Combine(root, "out.txt");
            string records = Path.Combine(root, "records");
            string mode = replace ? "replace" : "create";
            File.WriteAllText(Path.Combine(first, "1.txt"), "winner");
            File.WriteAllText(Path.Combine(second, "1.txt"), "old");
            var history = new OutputHistory(records);
            var merger = new Merger(history);
            if (replace) Write(merger, merger.Scan(second, Token), output, Token);
            File.WriteAllText(Path.Combine(second, "1.txt"), "stale");
            var destination = merger.CheckDestination(output);
            using (var ready = new EventWaitHandle(false, EventResetMode.ManualReset, "MergeTxt-ready-" + id))
            using (var release = new EventWaitHandle(false, EventResetMode.ManualReset, "MergeTxt-release-" + id))
            using (var child = Process.Start(new ProcessStartInfo(typeof(MergerTests).Assembly.Location, id)
                { UseShellExecute = false, CreateNoWindow = true }))
            {
                bool waited = false;
                try
                {
                    if (!ready.WaitOne(10000)) throw new TimeoutException("Child never reached commit");
                    string independent = Path.Combine(root, "different.txt");
                    Write(merger, merger.Scan(second, Token), independent, Token);
                    Check(history.IsUnchanged(independent) && !child.HasExited, mode + ": unrelated destination not blocked");
                    using (var cts = new CancellationTokenSource(5000))
                    {
                        var cancelled = new Merger(new OutputHistory(records, step => {
                            if (step == SaveStep.Waiting) { waited = true; cts.Cancel(); }
                        }));
                        using (var staged = cancelled.Prepare(cancelled.Scan(second, Token), destination, cts.Token))
                            ExpectCancellation(() => staged.Commit(cts.Token), mode + ": cancel while another process owns target");
                        Check(waited && (replace ? File.ReadAllText(output).EndsWith("old") : !File.Exists(output)),
                            mode + ": no change while locked");
                    }
                    bool contended = false;
                    var losing = new Merger(new OutputHistory(records, step => {
                        if (step == SaveStep.Waiting) { contended = true; release.Set(); }
                    }));
                    using (var pending = losing.Prepare(losing.Scan(second, Token), destination, Token))
                        Refused(() => pending.Commit(Token), mode + ": stale writer refused after acquiring lock");
                    Check(contended, mode + ": forced cross-process overlap");
                }
                finally
                {
                    release.Set();
                    if (!child.WaitForExit(15000)) throw new TimeoutException("Child did not exit");
                }
                Check(child.ExitCode == 0 && history.IsUnchanged(output) &&
                    File.ReadAllText(output) == "========== 1. 1.txt ==========\r\nwinner" &&
                    Directory.GetFiles(root, ".merge-*.tmp").Length == 0, mode + ": one winner and matching history");
            }
        }
        finally { Directory.Delete(root, true); }
    }

    private static void HistoryRefused(Action action, HistoryState state, string reason)
    {
        try { action(); }
        catch (HistoryException e)
        {
            Check(e.State == state && e.Message.Contains("F5"), reason);
            return;
        }
        throw new Exception(reason);
    }

    private static void HistoryProtection(string root)
    {
        string input = Directory.CreateDirectory(Path.Combine(root, "history-source")).FullName;
        string records = Path.Combine(root, "history-state");
        string output = Path.Combine(input, "merged.txt");
        var merger = new Merger(new OutputHistory(records));
        File.WriteAllText(Path.Combine(input, "source.txt"), "text");
        Write(merger, merger.Scan(input, Token), output, Token);
        var approved = merger.CheckDestination(output);
        var original = File.ReadAllBytes(output);
        string record = Directory.GetFiles(records).Single();
        string good = File.ReadAllText(record);
        var batch = merger.Scan(input, Token);
        using (var pending = merger.Prepare(batch, approved, Token))
        {
            File.WriteAllText(record, "broken");
            HistoryRefused(() => merger.Scan(input, Token), HistoryState.Damaged, "Corrupt history cannot silently enter the input list");
            Refused(() => merger.CheckDestination(output), "Corrupt record blocks replacement");
            Refused(() => pending.Commit(Token), "Corrupt record after approval stops commit");
        }
        Check(File.ReadAllBytes(output).SequenceEqual(original) && !Directory.GetFiles(input, "*.tmp").Any(),
            "Damaged history preserves output and cleans staging file");
        File.WriteAllText(record, good);
        using (File.Open(record, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            HistoryRefused(() => merger.Scan(input, Token), HistoryState.Unreadable, "Locked record stops scan");
            Refused(() => merger.CheckDestination(output), "Locked record blocks replacement");
        }
        using (File.Open(output, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Refused(() => merger.Scan(input, Token), "Cannot read a recorded result: request a rescan");
        Check(merger.Scan(input, Token).Previous == 1 && merger.CheckDestination(output).Replace,
            "Restoring access restores recognition");
        File.Delete(record);
        Check(merger.Scan(input, Token).Files.Count == 2, "A deleted record cannot identify prior output");
        Refused(() => merger.CheckDestination(output), "No history never permits replacement");
        string blocked = Path.Combine(root, "blocked-history");
        File.WriteAllText(blocked, "not a directory");
        var unavailable = new Merger(new OutputHistory(blocked));
        HistoryRefused(() => unavailable.Scan(input, Token), HistoryState.Unavailable, "History directory unavailable blocks silent merge");
        var invalidParent = new Merger(new OutputHistory(Path.Combine(blocked, "outputs")));
        HistoryRefused(() => invalidParent.Scan(input, Token), HistoryState.Unavailable, "Blocked history parent is not first use");
    }

    private static void ChangedDestination(string root)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "conflicts")).FullName;
        string output = Path.Combine(root, "changed.txt");
        string input = Path.Combine(folder, "1.txt");
        var history = new OutputHistory(Path.Combine(root, "conflict-history"));
        var merger = new Merger(history);
        File.WriteAllText(input, "original");
        Write(merger, merger.Scan(folder, Token), output, Token);
        var approved = merger.CheckDestination(output);
        File.WriteAllText(input, "replacement");
        using (var pending = merger.Prepare(merger.Scan(folder, Token), approved, Token))
        {
            File.WriteAllText(output, "manual edit");
            Refused(() => pending.Commit(Token), "Edited after approval: refuse");
        }
        Check(File.ReadAllText(output) == "manual edit" && !history.IsUnchanged(output), "Preserve edits");
        using (var pending = merger.Prepare(merger.Scan(folder, Token), approved, Token))
        {
            File.Delete(output);
            Refused(() => pending.Commit(Token), "Deleted after approval: refuse");
        }
        Check(!File.Exists(output) && Directory.GetFiles(root, ".merge-*.tmp").Length == 0,
            "Deleted target is not recreated");
        // Retry on a separate thread so recursive acquisition cannot mask a leaked mutex.
        var retry = System.Threading.Tasks.Task.Run(() => Write(merger, merger.Scan(folder, Token), output, Token));
        Check(retry.Wait(5000) && history.IsUnchanged(output), "Release target after failed validation");

        string blocked = Path.Combine(root, "not-a-directory");
        var unavailable = new Merger(new OutputHistory(blocked));
        var batch = unavailable.Scan(folder, Token);
        // Make the history directory unavailable after the successful scan.
        File.WriteAllText(blocked, "blocked");
        string fresh = Path.Combine(root, "no-record.txt");
        Write(unavailable, batch, fresh, Token);
        Check(!batch.HistorySaved && File.ReadAllText(fresh).EndsWith("replacement"),
            "History write failure reported separately from successful file creation");
        Refused(() => unavailable.CheckDestination(fresh), "Unrecorded output cannot be overwritten");
    }

    // Raise Windows ERROR_DISK_FULL during an actual temporary file write.
    // The host volume is never filled.
    private sealed class FullDiskStream : FileStream
    {
        public FullDiskStream(string path) : base(path, FileMode.CreateNew, FileAccess.Write, FileShare.None) { }
        public override void Write(byte[] bytes, int offset, int count)
        {
            base.Write(bytes, offset, Math.Min(8, count));
            throw new IOException("Simulated disk full", unchecked((int)0x80070070));
        }
    }

    private static void OutputFailures(string root)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "output-errors")).FullName;
        string input = Path.Combine(folder, "source.txt");
        string output = Path.Combine(root, "protected.txt");
        var history = new OutputHistory(Path.Combine(root, "error-history"));
        var merger = new Merger(history);
        File.WriteAllText(input, "keep");
        Write(merger, merger.Scan(folder, Token), output, Token);
        var original = File.ReadAllBytes(output);
        File.WriteAllText(input, "updated");
        using (File.Open(output, FileMode.Open, FileAccess.Read, FileShare.Read))
            Refused(() => Write(merger, merger.Scan(folder, Token), output, Token), "Locked destination refuses replacement");
        Check(File.ReadAllBytes(output).SequenceEqual(original) && history.IsUnchanged(output) &&
            Directory.GetFiles(root, ".merge-*.tmp").Length == 0, "Failed replace retains original and clears temp");
        var full = new Merger(history, path => new FullDiskStream(path));
        bool failed = false;
        try { Write(full, full.Scan(folder, Token), output, Token); }
        catch (IOException ex) { failed = (ex.HResult & 0xffff) == 112; }
        Check(failed && File.ReadAllBytes(output).SequenceEqual(original) && history.IsUnchanged(output) &&
            Directory.GetFiles(root, ".merge-*.tmp").Length == 0, "Disk full during flush aborts without losing the old file");
    }

    // Opt-in, on the same test entry point. Exclude fixture creation and verification.
    private static void Benchmark(string root, string name, int count, int kib)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "perf-" + name)).FullName;
        string block = new string('s', 1022) + "\r\n";
        for (int i = 0; i < count; i++)
            using (var writer = new StreamWriter(Path.Combine(folder, i + ".txt"), false, Utf8))
                for (int n = 0; n < kib; n++) writer.Write(block);
        if (name == "fallback")
            using (var tail = new FileStream(Path.Combine(folder, "0.txt"), FileMode.Append))
            {
                byte[] suffix = Encoding.GetEncoding(54936).GetBytes("中文");
                tail.Write(suffix, 0, suffix.Length);
            }

        var history = new OutputHistory(Path.Combine(root, "bench-history"));
        var merger = new Merger(history);
        for (int round = 1; round <= 3; round++)
        {
            string output = Path.Combine(root, name + round + ".txt");
            var watch = Stopwatch.StartNew();
            var batch = merger.Scan(folder, Token);
            var target = merger.CheckDestination(output);
            long scan = watch.ElapsedMilliseconds;
            long prepared;
            using (var pending = merger.Prepare(batch, target, Token, p => { }, 1, 100))
            {
                prepared = watch.ElapsedMilliseconds;
                pending.Commit(Token);
            }
            watch.Stop();
            long total = watch.ElapsedMilliseconds;
            using (var process = Process.GetCurrentProcess())
                Console.WriteLine("PERF {0} round={1} scan={2} prepare={3} commit={4} total={5} ms peak={6} KiB",
                    name, round, scan, prepared - scan, total - prepared, total, process.PeakWorkingSet64 / 1024);
            if (name == "fallback" && batch.Files[0].Format != "GB18030") throw new Exception("Expected fallback");
            Check(batch.Written == count && batch.HistorySaved && history.IsUnchanged(output) &&
                new FileInfo(output).Length > count * (long)kib * 1024, "Benchmark verified: " + name + " " + round);
            File.Delete(output);
        }
    }

    private static void RepeatSaves(string root)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "repeat")).FullName;
        string output = Path.Combine(folder, "merged.txt");
        var history = new OutputHistory(Path.Combine(root, "repeat-history"));
        var merger = new Merger(history);
        File.WriteAllText(Path.Combine(folder, "1.txt"), new string('r', 1024 * 1024));
        using (var process = Process.GetCurrentProcess())
        {
            for (int round = 1; round <= 10; round++)
            {
                var watch = Stopwatch.StartNew();
                var batch = merger.Scan(folder, Token);
                var scan = watch.ElapsedMilliseconds;
                var target = merger.CheckDestination(output);
                var validated = watch.ElapsedMilliseconds;
                using (var pending = merger.Prepare(batch, target, Token)) pending.Commit(Token);
                watch.Stop();
                using (File.Open(output, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                process.Refresh();
                Console.WriteLine("REPEAT round={0} scan={1} check={2} total={3} ms handles={4} privateKiB={5}",
                    round, scan, validated - scan, watch.ElapsedMilliseconds, process.HandleCount,
                    process.PrivateMemorySize64 / 1024);
                Check(batch.Written == 1 && batch.Previous == (round == 1 ? 0 : 1) &&
                    history.IsUnchanged(output) && !Directory.GetFiles(folder, "*.tmp").Any(),
                    "Repeated merge, rescan and exclusive reopen " + round);
            }
        }
    }

    private static void LargeFile(string root)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "large")).FullName;
        string input = Path.Combine(folder, "large.txt");
        string output = Path.Combine(folder, "merged.txt");
        var history = new OutputHistory(Path.Combine(root, "large-history"));
        var merger = new Merger(history);
        string block = new string('z', 65536);
        using (var writer = new StreamWriter(input, false, Utf8))
            for (int i = 0; i < 512; i++) writer.Write(block);
        for (int round = 1; round <= 2; round++)
        {
            var batch = merger.Scan(folder, Token);
            Write(merger, batch, output, Token);
            using (var reader = new StreamReader(output, Utf8))
            {
                if (reader.ReadLine() != "========== 1. large.txt ==========") throw new Exception("Wrong large header");
                var text = new char[block.Length];
                for (int i = 0; i < 512; i++)
                    if (reader.ReadBlock(text, 0, text.Length) != text.Length || new string(text) != block)
                        throw new Exception("Large body mismatch");
                Check(reader.Read() == -1 && batch.Written == 1 && batch.Previous == round - 1 &&
                    history.IsUnchanged(output), "32 MiB streamed and verified, round " + round);
            }
        }
    }

    private static void ExpectCancellation(Action action, string reason)
    {
        try { action(); }
        catch (OperationCanceledException) { Check(true, reason); return; }
        throw new Exception(reason);
    }

    private sealed class InterruptingStream : FileStream
    {
        private readonly CancellationTokenSource source;
        public InterruptingStream(string path, CancellationTokenSource source)
            : base(path, FileMode.CreateNew, FileAccess.Write, FileShare.None) { this.source = source; }

        public override void Write(byte[] bytes, int offset, int count)
        {
            base.Write(bytes, offset, count);
            if (Position >= 65536) source.Cancel();
        }
    }

    private static void Cancellation(string root)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "cancel-steps")).FullName;
        string input = Path.Combine(folder, "input.txt");
        string output = Path.Combine(root, "cancel-output.txt");
        string records = Path.Combine(root, "cancel-records");
        var history = new OutputHistory(records);
        var merger = new Merger(history);
        File.WriteAllText(input, "old");
        Write(merger, merger.Scan(folder, Token), output, Token);
        var destination = merger.CheckDestination(output);
        var old = File.ReadAllBytes(output);
        File.WriteAllText(input, new string('a', 200000));
        using (var cancel = new CancellationTokenSource())
        {
            var worker = new Merger(history, path => new InterruptingStream(path, cancel));
            var batch = worker.Scan(folder, Token);
            ExpectCancellation(() => { using (worker.Prepare(batch, destination, cancel.Token)) { } },
                "Cancel inside the first input");
            Check(batch.Written == 0 && File.ReadAllBytes(output).SequenceEqual(old) && history.IsUnchanged(output) &&
                Directory.GetFiles(root, ".merge-*.tmp").Length == 0, "Mid-file cancellation protects result and history");
        }
        foreach (SaveStep phase in new[] { SaveStep.Hashing, SaveStep.Committing })
        using (var cancel = new CancellationTokenSource())
        {
            var worker = new Merger(new OutputHistory(records, step => {
                if (step == phase) { cancel.Cancel(); cancel.Cancel(); }
            }));
            using (var staged = worker.Prepare(worker.Scan(folder, Token), destination, cancel.Token))
                ExpectCancellation(() => staged.Commit(cancel.Token), "Cancel while " + phase);
            Check(File.ReadAllBytes(output).SequenceEqual(old) && history.IsUnchanged(output) &&
                Directory.GetFiles(root, ".merge-*.tmp").Length == 0,
                "Cancelling " + phase + " preserves old bytes and history and removes temp");
        }
        using (var cancel = new CancellationTokenSource())
        {
            File.WriteAllText(Path.Combine(folder, "second.txt"), "second");
            var batch = merger.Scan(folder, Token);
            ExpectCancellation(() => {
                using (merger.Prepare(batch, destination, cancel.Token, p => { if (p.ProcessedFiles == 1) cancel.Cancel(); })) { }
            }, "Cancel after the first valid input");
            Check(batch.Written == 1 && batch.Skipped == 0, "Untouched files are not skipped on cancel");
            Check(batch.Written == 1 && File.ReadAllBytes(output).SequenceEqual(old) &&
                Directory.GetFiles(root, ".merge-*.tmp").Length == 0, "Stop before the next input and remove partial data");
        }
        using (var cancel = new CancellationTokenSource())
        {
            var worker = new Merger(new OutputHistory(records, step => cancel.Cancel()));
            ExpectCancellation(() => worker.Scan(root, cancel.Token), "Cancel scanning a previous output");
        }
        using (var cancel = new CancellationTokenSource())
        {
            string fresh = Path.Combine(root, "cancel-new.txt");
            var worker = new Merger(new OutputHistory(records, step => {
                if (step == SaveStep.Committing) cancel.Cancel();
            }));
            ExpectCancellation(() => Write(worker, worker.Scan(folder, Token), fresh, cancel.Token),
                "Cancel before final move");
            Check(!File.Exists(fresh) && Directory.GetFiles(root, ".merge-*.tmp").Length == 0,
                "Cancelled creation leaves no result or temporary file");
        }
    }

    private static void StreamingBoundaries(string root)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "boundaries")).FullName;
        string output = Path.Combine(root, "boundary-output.txt");
        var history = new OutputHistory(Path.Combine(root, "boundary-history"));
        var merger = new Merger(history);
        var expected = new StringBuilder();
        string padding = new string('v', 32767);
        var bodies = new[] { padding + "\r\n", padding + "\r\n\r", padding + "界🙂",
            padding + "\n\r", "甲\n\n乙", "丙", "\r", "\r\n", "\n\n", "" };
        var gaps = new[] { "\r\n", "", "\r\n\r\n", "", "\r\n\r\n", "\r\n\r\n", "", "", "", "" };
        for (int i = 0; i < bodies.Length; i++)
        {
            string name = (i + 1) + ".txt";
            File.WriteAllText(Path.Combine(folder, name), bodies[i], i == 4 ? Encoding.Unicode :
                i == 5 ? Encoding.UTF8 : Utf8);
            expected.Append("========== " + (i + 1) + ". " + name + " ==========\r\n" + bodies[i] + gaps[i]);
        }
        var bytes = Utf8.GetBytes(expected.ToString());
        for (int i = 0; i < 10; i++)
        {
            Write(merger, merger.Scan(folder, Token), output, Token);
            if (!File.ReadAllBytes(output).SequenceEqual(bytes) || !history.IsUnchanged(output))
                throw new Exception("Changed output or digest on iteration " + i);
            using (File.Open(output, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        }
        Check(!Directory.GetFiles(root, ".merge-*.tmp").Any(),
            "10 byte-exact saves: split CRLF, UTF-8 boundaries, BOM, mixed newlines, no locks or temp files");
    }

    private static void ProgressBytes(string root)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "weights")).FullName;
        string first = Path.Combine(folder, "1.txt");
        string second = Path.Combine(folder, "2.txt");
        string third = Path.Combine(folder, "3.txt");
        var merger = new Merger(new OutputHistory(Path.Combine(root, "weights-history")));
        var output = merger.CheckDestination(Path.Combine(root, "weights.txt"));
        var progress = new System.Collections.Generic.List<MergeProgress>();
        File.WriteAllText(first, new string('a', 1024), Utf8);
        File.WriteAllText(second, new string('b', 1024 * 1024 - 1026) + "中", Encoding.GetEncoding(54936));
        var batch = merger.Scan(folder, Token);
        using (merger.Prepare(batch, output, Token, progress.Add)) { }
        Check(progress[1].CurrentFileName == "2.txt" && progress[1].ProcessedBytes == 1024 &&
            progress[1].Percentage == 0, "Small first file is below 1% of total input");
        Check(progress.Select(p => p.Percentage).Distinct().Count() > 20 &&
            progress.Any(p => p.ProcessedFiles == 1 && p.Percentage == 50), "Large input advances within one file");
        Check(progress.Zip(progress.Skip(1), (a, b) => a.ProcessedBytes <= b.ProcessedBytes &&
            a.Percentage <= b.Percentage).All(ok => ok) && progress.All(p => p.Percentage < 100) &&
            progress.Last().ProcessedBytes == 1048576 && batch.Written == 2 &&
            batch.Files[1].Format == "GB18030", "Late decoder fallback is monotonic, bounded and counted once");

        File.WriteAllText(first, "");
        File.WriteAllText(second, "");
        progress.Clear();
        using (merger.Prepare(merger.Scan(folder, Token), output, Token, progress.Add)) { }
        Check(progress[1].Percentage == 50 && progress.Last().Percentage < 100, "Empty inputs use count progress");

        File.WriteAllBytes(first, new byte[1024]);
        File.WriteAllText(third, new string('x', 1024));
        progress.Clear();
        using (merger.Prepare(merger.Scan(folder, Token), output, Token, progress.Add)) { }
        Check(progress[1].SkippedFiles == 1 && progress[1].Percentage == 50 &&
            progress.Last().ProcessedBytes == 2048, "A skipped file consumes its remaining weight");

        progress.Clear();
        File.WriteAllText(third, new string('x', 1024 * 1024));
        using (merger.Prepare(merger.Scan(folder, Token), output, Token, progress.Add, 12, 60000)) { }
        Check(progress.Count == 2 && progress.Last().ProcessedFiles == 3 && progress.All(p => p.OperationId == 12),
            "Throttling retains the first and last snapshots");
    }

    private static void ProgressCounts(string root)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "counts")).FullName;
        for (int i = 1; i <= 100; i++)
            File.WriteAllBytes(Path.Combine(folder, i + ".txt"), i == 31 || i == 65 ? new byte[] { 0 } :
                Encoding.GetEncoding(54936).GetBytes("中文"));
        var merger = new Merger(new OutputHistory(Path.Combine(root, "counts-history")));
        var target = merger.CheckDestination(Path.Combine(root, "counts.txt"));
        var batch = merger.Scan(folder, Token);
        var events = new System.Collections.Generic.List<MergeProgress>();
        using (var stop = new CancellationTokenSource())
        {
            ExpectCancellation(() => {
                using (merger.Prepare(batch, target, stop.Token, p => {
                    events.Add(p);
                    if (p.ProcessedFiles == 67) stop.Cancel();
                }, 1)) { }
            }, "Stop after 67 files");
        }
        Check(events.Count == 68 && events.All(p => p.TotalFiles == 100 && p.OperationId == 1) &&
            events[0].ProcessedFiles == 0 && events[0].RemainingFiles == 100 && events[0].CurrentFileName == "1.txt",
            "100 files start at zero and show the current name");
        Check(events[30].SucceededFiles == 30 && events[30].SkippedFiles == 0 && events[30].RemainingFiles == 70,
            "30 processed, 30 successful, 70 remaining");
        var last = events.Last();
        Check(last.SucceededFiles == 65 && last.SkippedFiles == 2 && last.RemainingFiles == 33 &&
            batch.Written == 65 && batch.Skipped == 2, "Cancelled counts 67/100, 65 successful, 2 skipped, 33 left");
        events.Clear();
        batch = merger.Scan(folder, Token);
        using (merger.Prepare(batch, target, Token, events.Add, 2)) { }
        last = events.Last();
        Check(events[0].ProcessedFiles == 0 && events[0].OperationId == 2 && last.SucceededFiles == 98 &&
            last.RemainingFiles == 0 && last.SkippedFiles == 2 && batch.Files.Count(f => f.Failed) == 2,
            "Retry resets counts and counts each GB18030 retry once");
        foreach (var path in Directory.GetFiles(folder)) File.WriteAllBytes(path, new byte[] { 0 });
        batch = merger.Scan(folder, Token);
        using (merger.Prepare(batch, target, Token, p => last = p)) { }
        Check(last.ProcessedFiles == 100 && last.SucceededFiles == 0 && last.SkippedFiles == 100 &&
            last.RemainingFiles == 0 && !File.Exists(target.PathName), "All 100 failed with zero remaining");
    }

    private static void PartialReplacement(string root)
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "partial")).FullName;
        var history = new OutputHistory(Path.Combine(root, "partial-history"));
        var merger = new Merger(history);
        string first = Path.Combine(folder, "1.txt");
        string second = Path.Combine(folder, "2.txt");
        string output = Path.Combine(root, "complete.txt");
        File.WriteAllText(first, "first");
        File.WriteAllText(second, "second");
        Write(merger, merger.Scan(folder, Token), output, Token);
        var approved = merger.CheckDestination(output);
        var complete = File.ReadAllBytes(output);
        var refused = merger.Scan(folder, Token);
        var accepted = merger.Scan(folder, Token);
        File.Delete(second);
        bool blocked = false;
        using (var pending = merger.Prepare(refused, approved, Token))
        {
            try { pending.Commit(Token); }
            catch (InvalidOperationException) { blocked = true; }
        }
        Check(blocked && refused.Skipped == 1 && refused.Written == 1 &&
              File.ReadAllBytes(output).SequenceEqual(complete) && history.IsUnchanged(output) &&
              Directory.GetFiles(root, ".merge-*.tmp").Length == 0,
              "An initial approval cannot overwrite a complete result with a partial merge");
        using (var pending = merger.Prepare(accepted, approved, Token))
        {
            Check(pending.RequiresConfirmation, "Prompt only after partial replacement is known");
            pending.Commit(Token, true);
        }
        Check(File.ReadAllText(output) == "========== 1. 1.txt ==========\r\nfirst" &&
              history.IsUnchanged(output) && accepted.Files[1].Failed,
              "Explicit approval publishes only successful input and preserves failure details");
    }

    private static void Run(string root)
    {
        string folder = Directory.CreateDirectory(Path.Combine(root, "测试 目录")).FullName;
        var history = new OutputHistory(Path.Combine(root, "history"));
        var merger = new Merger(history);
        Func<string, string> path = name => Path.Combine(folder, name);
        Func<Batch> scan = () => merger.Scan(folder, Token);
        File.WriteAllText(path("排除.txtx"), "其他文件");
        Directory.CreateDirectory(path("sub"));
        File.WriteAllText(path(@"sub\嵌套.txt"), "子文件夹");
        Check(scan().Files.Count == 0, "Top level only, exact extension");

        string gbk = new string('a', 65535) + "简体中文";
        string emoji = new string('b', 32767) + "🌱\n末段";
        File.WriteAllText(path("第10章.TXT"), emoji, Utf8);
        File.WriteAllText(path("第1章.txt"), "第一行\r\n第二行\n", Encoding.UTF8);
        File.WriteAllText(path("第2章.txt"), gbk, Encoding.GetEncoding(936));
        File.WriteAllText(path("第3章.txt"), "第三章\r\n\r\n", Encoding.Unicode);
        File.WriteAllText(path("第4章.txt"), "第四章", Encoding.BigEndianUnicode);
        File.WriteAllText(path("第5章.txt"), "", Utf8);
        File.WriteAllText(path("第6章.txt"), "第六章", Encoding.UTF32);
        string result = path("任意结果.txt");
        var batch = scan();
        Check(batch.Files.Count == 7 && batch.Files.Last().Name == "第10章.TXT", "Natural ordering and mixed case");
        Write(merger, batch, result, Token);
        string expected = "========== 1. 第1章.txt ==========\r\n第一行\r\n第二行\n\r\n" +
            "========== 2. 第2章.txt ==========\r\n" + gbk + "\r\n\r\n" +
            "========== 3. 第3章.txt ==========\r\n第三章\r\n\r\n" +
            "========== 4. 第4章.txt ==========\r\n第四章\r\n\r\n" +
            "========== 5. 第5章.txt ==========\r\n\r\n" +
            "========== 6. 第6章.txt ==========\r\n第六章\r\n\r\n" +
            "========== 7. 第10章.TXT ==========\r\n" + emoji;
        Check(File.ReadAllBytes(result).SequenceEqual(Utf8.GetBytes(expected)), "Exact headers, line breaks, empty file, GBK, UTF-8/16/32 and chunk boundaries");
        Check(batch.HistorySaved && new OutputHistory(Path.Combine(root, "history")).IsUnchanged(result), "Output recognized across sessions");
        var next = scan();
        Check(next.Files.Count == 7 && next.Previous == 1, "Do not remerge a previous result");
        Write(merger, next, result, Token);
        Check(File.ReadAllText(result) == expected, "Replacing an approved merge is repeatable");
        File.WriteAllText(path("第5章.txt"), "changed", Utf8);
        var staged = scan();
        var target = merger.CheckDestination(result);
        using (var pending = merger.Prepare(staged, target, Token))
        {
            Check(!pending.RequiresConfirmation, "Complete replacement needs no extra prompt");
            Check(staged.Written == 7 && staged.Skipped == 0 && File.ReadAllText(result) == expected &&
                Directory.GetFiles(folder, ".merge-*.tmp").Length == 1, "Inspect a complete batch before publishing");
        }
        Check(Directory.GetFiles(folder, ".merge-*.tmp").Length == 0 && history.IsUnchanged(result),
            "Discarding a staged merge preserves destination and history");
        File.WriteAllText(path("第5章.txt"), "", Utf8);
        Refused(() => Write(merger, scan(), path("第1章.txt"), Token), "Protect originals");
        var previousTime = File.GetLastWriteTimeUtc(result);
        File.WriteAllText(result, expected.Replace("第一行", "改过了"), Utf8);
        File.SetLastWriteTimeUtc(result, previousTime);
        Check(!history.IsUnchanged(result) && scan().Files.Count == 8, "Changed result is input even at equal size and time");
        Refused(() => merger.CheckDestination(result), "Protect edited results");

        folder = Directory.CreateDirectory(Path.Combine(root, "bad")).FullName;
        result = path("out.txt");
        File.WriteAllText(path("1.txt"), "开头", Utf8);
        File.WriteAllBytes(path("2.txt"), Encoding.UTF8.GetPreamble().Concat(new byte[80000].Select(b => (byte)65))
            .Concat(new byte[]{0xe4, 0xb8}).ToArray());
        File.WriteAllText(path("3.txt"), "锁定");
        File.WriteAllBytes(path("4.txt"), new byte[] { 65, 0, 66 });
        File.WriteAllText(path("5.txt"), "结尾", Utf8);
        File.WriteAllText(path("6.txt"), "删除");
        var errors = scan();
        File.Delete(path("6.txt"));
        using (File.Open(path("3.txt"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Write(merger, errors, result, Token);
        Check(errors.Written == 2 && errors.Skipped == 4 && errors.Files.Count(f => f.Failed) == 4, "Report invalid, locked, binary and missing files");
        Check(File.ReadAllText(result) == "========== 1. 1.txt ==========\r\n开头\r\n\r\n========== 2. 5.txt ==========\r\n结尾",
            "Failed input leaves no partial section and no numbering gap");
        File.Delete(path("1.txt"));
        File.Delete(path("3.txt"));
        File.Delete(path("5.txt"));
        var invalid = scan();
        Write(merger, invalid, path("empty.txt"), Token);
        Check(!File.Exists(path("empty.txt")) && invalid.Written == 0, "No empty output if all inputs fail");
        var before = File.ReadAllText(result);
        Write(merger, scan(), result, Token);
        Check(before == File.ReadAllText(result), "All failed keeps previous output");
        folder = Directory.CreateDirectory(Path.Combine(root, "cancel")).FullName;
        File.WriteAllText(path("valid.txt"), "valid", Utf8);
        var valid = scan();
        bool cancelled = false;
        try { Write(merger, valid, path("cancel.txt"), new CancellationToken(true)); }
        catch (OperationCanceledException) { cancelled = true; }
        Check(cancelled && Directory.GetFiles(folder, "*.tmp").Length == 0 && !File.Exists(path("cancel.txt")),
            "Cancellation must interrupt a valid input and leave no output or temporary files");
        Write(merger, scan(), path("retry.txt"), Token);
        Check(File.ReadAllText(path("retry.txt")) == Merger.Header(1, "valid.txt") + "\r\nvalid", "Valid input succeeds after cancellation");
    }
}
