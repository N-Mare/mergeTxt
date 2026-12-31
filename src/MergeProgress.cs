using System;
using System.Diagnostics;

namespace MergeTxt
{
    internal enum MergeStage { Reading, Verifying, Waiting, Saving, Completed }

    // Immutable: the UI never has to enumerate entries being updated by the worker.
    internal sealed class MergeProgress
    {
        public readonly int OperationId;
        public readonly MergeStage Stage;
        public readonly int TotalFiles, SucceededFiles, SkippedFiles;
        public readonly string CurrentFileName;
        public readonly long TotalBytes, ProcessedBytes;
        public readonly int Percentage;
        public int ProcessedFiles { get { return SucceededFiles + SkippedFiles; } }
        public int RemainingFiles { get { return TotalFiles - ProcessedFiles; } }

        public MergeProgress(int operationId, Batch batch, string currentFileName,
            MergeStage stage = MergeStage.Reading, long currentBytes = 0)
        {
            OperationId = operationId;
            Stage = stage;
            TotalFiles = batch.Files.Count;
            SucceededFiles = batch.Written;
            SkippedFiles = batch.Skipped;
            CurrentFileName = currentFileName;
            TotalBytes = batch.TotalBytes;
            ProcessedBytes = batch.FinishedBytes + currentBytes;
            // Reserve 100% for a successful move or replacement, including an empty input set of files.
            double fraction = TotalBytes > 0 ? (double)ProcessedBytes / TotalBytes
                : (double)ProcessedFiles / Math.Max(1, TotalFiles);
            Percentage = stage == MergeStage.Completed ? 100 : Math.Min(99, (int)(100 * fraction));
        }
    }

    // Single worker. Retrying a decoder starts at offset zero but does not earn the same bytes twice.
    internal sealed class MergeTracker
    {
        private readonly Batch batch;
        private readonly int id, interval;
        private readonly Action<MergeProgress> report;
        private readonly Stopwatch timer = new Stopwatch();
        private Entry current;
        private long highWater;

        public MergeTracker(Batch batch, int id, Action<MergeProgress> report, int interval)
        {
            this.batch = batch;
            this.id = id;
            this.report = report;
            this.interval = interval;
        }

        public void Begin(Entry file)
        {
            current = file;
            highWater = 0;
            Update();
        }

        public void Read(long offset)
        {
            long position = Math.Min(current.InputSize, offset);
            if (position <= highWater) return;
            highWater = position;
            if (position < current.InputSize) Update();
        }

        public void Finish()
        {
            // Failed inputs still consume their full weight; the next snapshot includes the skip.
            batch.FinishedBytes += current.InputSize;
        }

        private void Update()
        {
            if (report == null || (timer.IsRunning && timer.ElapsedMilliseconds < interval)) return;
            timer.Restart();
            report(new MergeProgress(id, batch, current.Name, MergeStage.Reading, highWater));
        }
    }
}
