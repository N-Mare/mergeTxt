using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace MergeTxt
{
    // Approval applies to one path and the exact contents seen in the dialog.
    internal sealed class Destination
    {
        public readonly string PathName;
        public readonly string OriginalDigest;
        public bool Replace { get { return OriginalDigest != null; } }

        public Destination(string path, string originalDigest)
        {
            PathName = path;
            OriginalDigest = originalDigest;
        }
    }

    internal enum HistoryState { Missing, Unchanged, Edited, Damaged, Unreadable, Unavailable }

    internal sealed class HistoryException : IOException
    {
        public readonly HistoryState State;
        public HistoryException(HistoryState state, string message)
            : base(message + "\n为避免重复合并或误覆盖，请检查记录、文件占用和访问权限，恢复后按 F5 刷新。")
        {
            State = state;
        }
    }

    internal enum SaveStep { Hashing, Waiting, Committing }

    // Only the path digest and content digest are persisted. A name alone
    // can never mark a user-supplied text file as an earlier merge.
    internal sealed class OutputHistory
    {
        private readonly string directory;

        private readonly Action<SaveStep> progress;

        public OutputHistory(string directory, Action<SaveStep> progress = null)
        {
            this.directory = directory;
            this.progress = progress;
        }

        private static string PathKey(string file)
        {
            string path = Path.GetFullPath(file).ToUpperInvariant();
            using (var sha = SHA256.Create())
                return BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(path))).Replace("-", "");
        }

        private string RecordPath(string file)
        {
            return Path.Combine(directory, PathKey(file) + ".sha256");
        }

        private string Digest(Stream stream, CancellationToken token)
        {
            using (var sha = SHA256.Create())
            {
                bool first = true;
                var bytes = new byte[65536];
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    int read = stream.Read(bytes, 0, bytes.Length);
                    if (read == 0) break;
                    sha.TransformBlock(bytes, 0, read, bytes, 0);
                    if (first && progress != null) progress(SaveStep.Hashing);
                    first = false;
                }
                sha.TransformFinalBlock(bytes, 0, 0);
                token.ThrowIfCancellationRequested();
                return Convert.ToBase64String(sha.Hash);
            }
        }

        private HistoryException Unavailable()
        {
            return new HistoryException(HistoryState.Unavailable, "无法访问历史记录目录，历史保护暂不可用。\n" + directory);
        }

        // A missing directory is normal on first use. File.Exists alone hides access errors.
        public bool CheckDirectory()
        {
            var current = new DirectoryInfo(directory);
            bool missing = false;
            while (current != null)
            {
                try
                {
                    if ((File.GetAttributes(current.FullName) & FileAttributes.Directory) == 0) throw Unavailable();
                    if (missing) return false;
                    using (var entries = Directory.EnumerateFileSystemEntries(directory).GetEnumerator())
                        entries.MoveNext();
                    return true;
                }
                catch (FileNotFoundException) { missing = true; }
                catch (DirectoryNotFoundException) { missing = true; }
                catch (IOException) { throw Unavailable(); }
                catch (UnauthorizedAccessException) { throw Unavailable(); }
                current = current.Parent;
            }
            throw Unavailable();
        }

        public bool IsUnchanged(string file, CancellationToken token = default(CancellationToken))
        {
            string digest;
            return Inspect(file, token, out digest) == HistoryState.Unchanged;
        }

        public string KnownDigest(string file, CancellationToken token)
        {
            string digest;
            return Inspect(file, token, out digest) == HistoryState.Unchanged ? digest : null;
        }

        // File.Exists masks access errors. Only an explicit "file not found" is a cheap miss.
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFileAttributesW(string path);

        private HistoryState Inspect(string file, CancellationToken token, out string expected)
        {
            token.ThrowIfCancellationRequested();
            expected = null;
            string path = RecordPath(file);
            if (GetFileAttributesW(path) == uint.MaxValue && Marshal.GetLastWin32Error() == 2)
                return HistoryState.Missing;
            try
            {
                using (var stream = File.OpenRead(path))
                {
                    // Bound the read even for a damaged or accidentally replaced record.
                    if (stream.Length > 128) throw new FormatException();
                    using (var reader = new StreamReader(stream, Encoding.UTF8))
                        expected = reader.ReadToEnd();
                }
                byte[] bytes = Convert.FromBase64String(expected);
                if (bytes.Length != 32 || Convert.ToBase64String(bytes) != expected) throw new FormatException();
            }
            catch (FileNotFoundException) { return HistoryState.Missing; }
            catch (DirectoryNotFoundException)
            {
                if (!CheckDirectory()) return HistoryState.Missing;
                throw Unavailable();
            }
            catch (FormatException)
            {
                throw new HistoryException(HistoryState.Damaged, "历史记录已损坏，无法确认文件来源。\n" + file + "\n" + path);
            }
            catch (IOException) { throw Unreadable(file); }
            catch (UnauthorizedAccessException) { throw Unreadable(file); }

            try
            {
                using (var stream = File.OpenRead(file))
                    return expected == Digest(stream, token) ? HistoryState.Unchanged : HistoryState.Edited;
            }
            catch (IOException) { throw Unreadable(file); }
            catch (UnauthorizedAccessException) { throw Unreadable(file); }
        }

        private static HistoryException Unreadable(string file)
        {
            return new HistoryException(HistoryState.Unreadable, "无法读取历史记录或校验已记录的文件。\n" + file);
        }

        private bool Remember(string file, string digest)
        {
            try
            {
                Directory.CreateDirectory(directory);
                File.WriteAllText(RecordPath(file), digest);
                return true;
            }
            catch (IOException) { return false; }
            catch (UnauthorizedAccessException) { return false; }
        }

        private void Acquire(Mutex gate, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (gate.WaitOne(0)) return;
                if (progress != null) progress(SaveStep.Waiting);
                do { token.ThrowIfCancellationRequested(); } while (!gate.WaitOne(50));
            }
            catch (AbandonedMutexException)
            {
                // We now own the mutex. Revalidate as usual after an interrupted writer.
            }
        }

        public bool Publish(string temporary, Destination target, CancellationToken token)
        {
            string output = target.PathName;
            string digest;
            using (var stream = File.OpenRead(temporary))
                digest = Digest(stream, token);

            // Mutex ownership is thread-affine. Keep validation, commit and history synchronous.
            using (var gate = new Mutex(false, @"Global\MergeTxt-" + PathKey(output)))
            {
                Acquire(gate, token);
                try
                {
                    bool changed = target.Replace
                        ? KnownDigest(output, token) != target.OriginalDigest
                        : File.Exists(output);
                    if (changed)
                        throw new IOException("目标文件已发生变化，未保存本次结果。请重新选择保存位置。");
                    if (progress != null) progress(SaveStep.Committing);
                    // Once the filesystem operation starts, always finish history.
                    token.ThrowIfCancellationRequested();
                    if (target.Replace) File.Replace(temporary, output, null);
                    else File.Move(temporary, output);
                    return Remember(output, digest);
                }
                finally { gate.ReleaseMutex(); }
            }
        }
    }
}
