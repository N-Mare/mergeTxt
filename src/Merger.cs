using System;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace MergeTxt
{
    internal sealed class Entry
    {
        public string PathName { get; private set; }
        public string Name { get { return Path.GetFileName(PathName); } }
        public long InputSize { get; set; }
        public int Number { get; set; }
        public string Format { get; set; }
        public string Error { get; set; }
        public string Index { get { return Number == 0 ? "—" : Number.ToString("00"); } }
        public string Detail { get { return Error == null ? Format : "跳过 · " + Error; } }
        public bool Failed { get { return Error != null; } }

        public Entry(string path, int number)
        {
            PathName = path;
            Number = number;
        }
    }

    internal sealed class Batch
    {
        public readonly List<Entry> Files = new List<Entry>();
        public long TotalBytes, FinishedBytes;
        public int Previous;
        public int Written;
        public bool HistorySaved;
        public int Skipped;
    }

    // Owns exactly one temporary file until the caller publishes or discards it.
    internal sealed class PendingMerge : IDisposable
    {
        private readonly OutputHistory history;
        private readonly Destination target;
        private readonly Batch batch;
        private string temporary;

        internal PendingMerge(OutputHistory history, Destination target, Batch batch, string temporary)
        {
            this.history = history;
            this.target = target;
            this.batch = batch;
            this.temporary = temporary;
        }

        public bool RequiresConfirmation
        {
            get { return target.Replace && batch.Written > 0 && batch.Skipped > 0; }
        }

        public void Commit(CancellationToken token, bool allowPartialReplacement = false)
        {
            if (temporary == null) throw new ObjectDisposedException("PendingMerge");
            token.ThrowIfCancellationRequested();
            if (batch.Written == 0) return;
            if (RequiresConfirmation && !allowPartialReplacement)
                throw new InvalidOperationException("部分文件合并失败，尚未确认替换原文件。");
            batch.HistorySaved = history.Publish(temporary, target, token);
            temporary = null;
        }

        public void Dispose()
        {
            if (temporary != null) File.Delete(temporary);
            temporary = null;
        }
    }

    internal sealed class Merger
    {
        private readonly OutputHistory history;
        private readonly Func<string, FileStream> createTemporary;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly Encoding Chinese = Encoding.GetEncoding(54936,
            EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        private static readonly Encoding[] WithBom = {
            new UTF32Encoding(false, true, true), new UTF32Encoding(true, true, true),
            new UTF8Encoding(true, true), new UnicodeEncoding(false, true, true),
            new UnicodeEncoding(true, true, true)
        };

        private sealed class Buffers
        {
            public readonly byte[] Bytes = new byte[32768];
            public readonly char[] Text = new char[32768 + 4];
        }

        public Merger(OutputHistory history, Func<string, FileStream> createTemporary = null)
        {
            this.history = history;
            this.createTemporary = createTemporary ?? (path =>
                new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None));
        }

        [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
        private static extern int StrCmpLogicalW(string left, string right);

        private static int CompareNames(FileInfo a, FileInfo b)
        {
            int order = StrCmpLogicalW(a.Name, b.Name);
            return order != 0 ? order : StringComparer.Ordinal.Compare(a.Name, b.Name);
        }

        public Batch Scan(string folder, CancellationToken token, Action<int> discovered = null)
        {
            var batch = new Batch();
            token.ThrowIfCancellationRequested();
            var paths = new List<FileInfo>();
            var timer = Stopwatch.StartNew();
            foreach (var file in new DirectoryInfo(folder).EnumerateFiles())
            {
                token.ThrowIfCancellationRequested();
                if (!string.Equals(file.Extension, ".txt", StringComparison.OrdinalIgnoreCase)) continue;
                paths.Add(file);
                if (discovered != null && timer.ElapsedMilliseconds >= 100)
                {
                    discovered(paths.Count);
                    timer.Restart();
                }
            }
            if (discovered != null) discovered(paths.Count);
            bool hasHistory = history.CheckDirectory();
            paths.Sort(CompareNames);
            foreach (var file in paths)
            {
                token.ThrowIfCancellationRequested();
                if (hasHistory && history.IsUnchanged(file.FullName, token)) { batch.Previous++; continue; }
                var entry = new Entry(file.FullName, batch.Files.Count + 1);
                // Directory enumeration supplies the size without opening the file.
                // A missing/inaccessible input will still be reported by Prepare.
                try { entry.InputSize = file.Length; }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
                batch.TotalBytes += entry.InputSize;
                batch.Files.Add(entry);
            }
            return batch;
        }

        public static string Header(int number, string fileName)
        {
            return "========== " + number + ". " + fileName + " ==========";
        }

        public Destination CheckDestination(string output, CancellationToken token = default(CancellationToken))
        {
            token.ThrowIfCancellationRequested();
            output = Path.GetFullPath(output);
            if (!string.Equals(Path.GetExtension(output), ".txt", StringComparison.OrdinalIgnoreCase))
                throw new IOException("请使用 .txt 扩展名保存结果。");
            if (!File.Exists(output)) return new Destination(output, null);
            string digest = history.KnownDigest(output, token);
            if (digest == null)
                throw new IOException("这个文件已存在。为保护原文件，请换一个文件名或保存位置。");
            return new Destination(output, digest);
        }

        public PendingMerge Prepare(Batch batch, Destination target, CancellationToken token,
            Action<MergeProgress> report = null, int operationId = 0, int intervalMs = 0)
        {
            token.ThrowIfCancellationRequested();
            string output = target.PathName;
            if (batch.Files.Any(f => string.Equals(Path.GetFullPath(f.PathName), output, StringComparison.OrdinalIgnoreCase)))
                throw new IOException("不能覆盖待合并的原文件，请换一个文件名。");

            string temp = Path.Combine(Path.GetDirectoryName(output), ".merge-" + Guid.NewGuid().ToString("N") + ".tmp");
            bool created = false;
            try
            {
                using (var dest = createTemporary(temp))
                {
                    created = true;
                    string gap = "";
                    var buffer = new Buffers();
                    var tracker = new MergeTracker(batch, operationId, report, intervalMs);
                    foreach (Entry file in batch.Files)
                    {
                        token.ThrowIfCancellationRequested();
                        tracker.Begin(file);
                        token.ThrowIfCancellationRequested();
                        long start = dest.Position;
                        file.Number = batch.Written + 1;
                        try
                        {
                            gap = Append(file, dest, gap, buffer, token, tracker);
                            batch.Written++;
                        }
                        catch (SourceProblem ex)
                        {
                            Rewind(dest, start);
                            batch.Skipped++;
                            file.Error = ex.Message;
                            file.Number = 0;
                        }
                        tracker.Finish();
                    }
                }
                token.ThrowIfCancellationRequested();
                if (report != null) report(new MergeProgress(operationId, batch, null));
                token.ThrowIfCancellationRequested();
                var pending = new PendingMerge(history, target, batch, temp);
                created = false; // ownership transferred to pending
                return pending;
            }
            finally
            {
                if (created) File.Delete(temp);
            }
        }

        // Only input failures can be skipped. A failed write must abort the
        // complete operation, including when it occurs during a buffer flush.
        private sealed class SourceProblem : Exception
        {
            public SourceProblem(string message) : base(message) { }
        }

        private static T ReadSource<T>(Func<T> read)
        {
            try { return read(); }
            catch (FileNotFoundException) { throw new SourceProblem("文件已不存在"); }
            catch (UnauthorizedAccessException) { throw new SourceProblem("没有读取权限"); }
            catch (IOException ex)
            {
                int code = ex.HResult & 0xffff;
                if (code == 32 || code == 33) throw new SourceProblem("文件被占用");
                throw new SourceProblem("读取失败 · " + ex.Message);
            }
        }

        private static void Rewind(FileStream dest, long start)
        {
            dest.SetLength(start);
            dest.Position = start;
        }

        private static string Append(Entry file, FileStream dest, string gap, Buffers buffer, CancellationToken token, MergeTracker tracker)
        {
            using (var source = ReadSource(() => File.OpenRead(file.PathName)))
            {
                var head = new byte[4];
                int count = ReadSource(() => source.Read(head, 0, head.Length));
                var encoding = WithBom.FirstOrDefault(e => head.Take(count).Take(e.GetPreamble().Length)
                    .SequenceEqual(e.GetPreamble()));
                long start = dest.Position;
                string prefix = gap + Header(file.Number, file.Name) + "\r\n";
                try
                {
                    try
                    {
                        return CopyText(file, source, dest, encoding ?? Utf8, prefix, buffer, token, tracker);
                    }
                    catch (DecoderFallbackException)
                    {
                        if (encoding != null) throw;
                        // UTF-8 can fail far into a file. Discard the entire
                        // partial section, including its header, before retry.
                        Rewind(dest, start);
                        return CopyText(file, source, dest, Chinese, prefix, buffer, token, tracker);
                    }
                }
                catch (DecoderFallbackException)
                {
                    throw new SourceProblem("无法识别编码或文本已损坏");
                }
            }
        }

        // Only the final two line breaks affect the gap. A CRLF can span two decoded blocks.
        private static int TrailingBreaks(char[] text, int length, int prior, char previous)
        {
            int count = 0;
            for (int i = length - 1; i >= 0; i--)
            {
                char c = text[i];
                if (c != '\r' && c != '\n') return count;
                if (c == '\n' && (i == 0 ? previous : text[i - 1]) == '\r') continue;
                if (++count == 2) return 2;
            }
            return Math.Min(2, prior + count);
        }

        private static string CopyText(Entry file, FileStream source, FileStream dest, Encoding encoding,
            string prefix, Buffers buffer, CancellationToken token, MergeTracker tracker)
        {
            long offset = ReadSource(() => source.Seek(encoding.GetPreamble().Length, SeekOrigin.Begin));
            // A section header already ends with one line break. Preserve
            // original line endings and add only the missing gap before the next file.
            int lineBreaks = 1;
            char previous = '\n';
            var decoder = encoding.GetDecoder();
            // Strictly validate every block. A valid UTF-8 body is already in output encoding.
            bool direct = encoding.CodePage == Encoding.UTF8.CodePage;
            using (var writer = direct ? null : new StreamWriter(dest, new UTF8Encoding(false), 16384, true))
            {
                if (direct)
                {
                    byte[] header = Utf8.GetBytes(prefix);
                    dest.Write(header, 0, header.Length);
                }
                else writer.Write(prefix);
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    int bytes = ReadSource(() => source.Read(buffer.Bytes, 0, buffer.Bytes.Length));
                    offset += bytes;
                    tracker.Read(offset);
                    // Flush at EOF so a truncated multibyte character is reported.
                    int length = decoder.GetChars(buffer.Bytes, 0, bytes, buffer.Text, 0, bytes == 0);
                    char[] text = buffer.Text;
                    for (int i = 0; i < length; i++)
                        if (text[i] == '\0') throw new SourceProblem("含有空字符，可能是二进制文件");
                    if (length > 0)
                    {
                        lineBreaks = TrailingBreaks(text, length, lineBreaks, previous);
                        previous = text[length - 1];
                    }
                    if (direct) dest.Write(buffer.Bytes, 0, bytes);
                    else writer.Write(text, 0, length);
                    if (bytes == 0) break;
                }
            }
            file.Format = encoding.WebName.ToUpperInvariant();
            return lineBreaks >= 2 ? "" : lineBreaks == 1 ? "\r\n" : "\r\n\r\n";
        }
    }
}
