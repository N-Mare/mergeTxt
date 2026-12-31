namespace MergeTxt
{
    // Immutable: the UI never has to enumerate entries being updated by the worker.
    internal sealed class MergeProgress
    {
        public readonly int OperationId;
        public readonly int TotalFiles, SucceededFiles, SkippedFiles;
        public readonly string CurrentFileName;
        public int ProcessedFiles { get { return SucceededFiles + SkippedFiles; } }
        public int RemainingFiles { get { return TotalFiles - ProcessedFiles; } }

        public MergeProgress(int operationId, Batch batch, string currentFileName)
        {
            OperationId = operationId;
            TotalFiles = batch.Files.Count;
            SucceededFiles = batch.Written;
            SkippedFiles = batch.Skipped;
            CurrentFileName = currentFileName;
        }
    }
}
