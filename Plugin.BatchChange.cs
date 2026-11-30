using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Articy.Api;
using Articy.Api.Data;
using Articy.Utils;

namespace Kurisu.VoiceOverTools
{
    public partial class Plugin
    {
        // articy runs its whole re-import routine (progress dialog, claim check, processing) once per
        // ChangeAsset call, about two seconds each, so a few hundred single calls take minutes. ChangeAssets
        // takes a list, and batches keep the progress moving and a failure contained.
        private const int ChangeBatchSize = 25;

        /// <summary>One asset to point at a new file, with whatever the caller needs to finish it afterwards.</summary>
        private sealed class AssetChange<T>
        {
            public T Item;
            public ObjectProxy Asset;
            public string NewFile;
            public string Error;
        }

        /// <summary>What a batched run did, for the report.</summary>
        private sealed class BatchRunSummary
        {
            public int Batches;
            public double Seconds;
            public bool Stopped;
            public int NotStarted;
            public readonly List<string> ArticyErrors = new();

            public string TimingLine(int aFiles) =>
                Batches == 0 || aFiles == 0
                    ? "No files were changed."
                    : $"{aFiles} file(s) in {Batches} batch(es), {Seconds:0.0} s, about {Seconds / aFiles:0.00} s per file.";
        }

        /// <summary>
        /// Points each prepared asset at its new file through articy's batch call, a batch at a time.
        /// <paramref name="aPrepare"/> readies one item (copies or stages its file) just before its batch, so
        /// stopping early leaves nothing half done; it returns null when the item is not ready, and fills
        /// in the error. <paramref name="aFinish"/> runs for each item of a batch once articy is done with
        /// it, and throws when the change did not take.
        /// </summary>
        private BatchRunSummary RunAssetChangeBatches<T>(
            IReadOnlyList<T> aItems,
            Func<T, AssetChange<T>> aPrepare,
            Action<AssetChange<T>> aFinish,
            Action<T, string> aFailed,
            BatchProgressWindow aWindow,
            string aPhase)
        {
            var summary = new BatchRunSummary();
            int total = aItems.Count;
            int done = 0;
            var batchCount = (total + ChangeBatchSize - 1) / ChangeBatchSize;
            var clock = Stopwatch.StartNew();

            for (int start = 0; start < total; start += ChangeBatchSize)
            {
                DrainDispatcher();
                if (aWindow.StopRequested)
                {
                    summary.Stopped = true;
                    summary.NotStarted = total - start;
                    break;
                }

                var batchNumber = start / ChangeBatchSize + 1;
                var slice = aItems.Skip(start).Take(ChangeBatchSize).ToList();
                var changes = new List<AssetChange<T>>();

                foreach (var item in slice)
                {
                    AssetChange<T> change;
                    try { change = aPrepare(item); }
                    catch (Exception ex) { aFailed(item, ex.Message); continue; }
                    if (change == null) continue;
                    changes.Add(change);
                }

                var handler = new WindowProgressHandler(aWindow, aPhase, done, total, $"Batch {batchNumber} of {batchCount}");
                if (changes.Count > 0)
                {
                    try
                    {
                        Session.ChangeAssets(new ChangeAssetArgs
                        {
                            Changes = changes.Select(c => new ObjectWithPayload<string>(c.Asset, c.NewFile)).ToList(),
                            ProgressHandler = handler,
                        });
                        Session.WaitForAssetProcessing(new WaitForAssetProcessingArgs());
                    }
                    catch (Exception ex)
                    {
                        foreach (var c in changes) aFailed(c.Item, "articy refused the batch: " + ex.Message);
                        changes.Clear();
                    }
                }
                summary.ArticyErrors.AddRange(handler.Errors);

                foreach (var change in changes)
                {
                    try { aFinish(change); }
                    catch (Exception ex) { aFailed(change.Item, ex.Message); }
                }

                summary.Batches++;
                done += slice.Count;
                aWindow.Report(aPhase, done, total,
                    $"Batch {batchNumber} of {batchCount} done, {clock.Elapsed.TotalSeconds:0} s so far");
            }

            summary.Seconds = clock.Elapsed.TotalSeconds;
            return summary;
        }

        /// <summary>
        /// Feeds articy's own progress inside a batch into the progress window, and collects the errors
        /// it reports. articy's steps move the bar within the batch; the batch boundaries keep it honest
        /// if articy reports nothing.
        /// </summary>
        private sealed class WindowProgressHandler : IProgressHandler
        {
            private readonly BatchProgressWindow _window;
            private readonly string _phase;
            private readonly int _doneBefore;
            private readonly int _total;
            private readonly string _batchLabel;
            private double _max;
            private double _value;

            public readonly List<string> Errors = new();

            public WindowProgressHandler(BatchProgressWindow aWindow, string aPhase, int aDoneBefore, int aTotal, string aBatchLabel)
            {
                _window = aWindow;
                _phase = aPhase;
                _doneBefore = aDoneBefore;
                _total = aTotal;
                _batchLabel = aBatchLabel;
                Update(null);
            }

            public void SetMaxProgress(double aMax)
            {
                _max = aMax;
                _value = 0;
            }

            public void Step(double aStep)
            {
                _value += aStep;
                Update(null);
            }

            public void ResetProgress() => _value = 0;

            public void ReportProgress(string aMessage, LogEntryType aType) => Update(aMessage);

            public void ReportProgress(string aMessage, bool aFlag, LogEntryType aType) => Update(aMessage);

            public void ReportError(string aMessage)
            {
                if (!string.IsNullOrWhiteSpace(aMessage)) Errors.Add(aMessage);
            }

            private void Update(string aMessage)
            {
                var within = _max > 0 ? Math.Min(1, _value / _max) : 0;
                var batchSize = Math.Min(ChangeBatchSize, _total - _doneBefore);
                var detail = string.IsNullOrWhiteSpace(aMessage) ? _batchLabel : _batchLabel + ": " + aMessage;
                _window.Report(_phase, _doneBefore + within * batchSize, _total, detail);
            }
        }
    }
}
