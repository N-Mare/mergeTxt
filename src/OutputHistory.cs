using System;
using System.IO;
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

        public bool IsUnchanged(string file, CancellationToken token = default(CancellationToken))
        {
            return KnownDigest(file, token) != null;
        }

        public string KnownDigest(string file, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                string record = RecordPath(file);
                if (!File.Exists(record)) return null;
                string expected = File.ReadAllText(record);
                using (var stream = File.OpenRead(file))
                    return expected == Digest(stream, token) ? expected : null;
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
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
