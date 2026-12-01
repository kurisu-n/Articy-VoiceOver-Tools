using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using Articy.Api;
using Articy.Api.Plugins;
using Articy.ModelFramework;
using Kurisu.VoiceOverTools.Core;

namespace Kurisu.VoiceOverTools
{
    // Export / Import Voice-Overs: the articy side. It turns the voice-overs under the picked object
    // into VoRecords, asks VoiceOverTransferCore for a plan (all naming and matching decisions live
    // there, testable without articy), and carries the plan out with articy calls.
    public partial class Plugin
    {
        private void OpenVoiceOverTransfer(MacroCommandDescriptor aDescriptor, List<ObjectProxy> aSelectedObjects)
        {
            var preselected = aSelectedObjects?.FirstOrDefault(o => o != null && o.IsValid)
                ?? Session.GetSystemFolder(SystemFolderNames.Flow);

            var window = new VoiceOverTransferWindow();
            window.Initialize(this, preselected, Session.GetVoiceOverLanguages() ?? new List<Articy.Api.Data.ApiLanguageInfo>(), Session.GetPrimaryLanguage()?.CultureName);
            Session.ShowDialog(window);
        }

        /// <summary>Opens articy's own object picker, starting at the current choice.</summary>
        internal ObjectProxy PickObject(ObjectProxy aCurrent)
        {
            var picker = new Articy.Api.UI.ObjectPickerDialog
            {
                RootObject = Session.GetSystemFolder(SystemFolderNames.Flow),
                SelectedObject = aCurrent,
                ShowHierarchy = true,
                AllowEmptySelection = false,
                ObjectFilter = o => o != null && (o.CanHaveChildren || o.ObjectType == ObjectType.DialogueFragment),
                TitleLid = "Pick the object to export or import voice-overs under",
                DescriptionLid = "Every voice-over below the picked object is included.",
            };
            return picker.ShowDialog() && picker.SelectedObject != null ? picker.SelectedObject : aCurrent;
        }

        internal static string DescribeObject(ObjectProxy aObject)
        {
            if (aObject == null) return "(nothing picked)";
            var path = TryGetFragmentPath(aObject);
            return string.IsNullOrEmpty(path) ? aObject.GetDisplayName() : path;
        }

        /// <summary>Every voice-over binding under the root, for the given cultures.</summary>
        internal List<VoRecord> CollectVoiceOvers(ObjectProxy aRoot, IReadOnlyCollection<string> aCultures)
        {
            var result = new List<VoRecord>();
            if (aRoot == null) return result;

            foreach (var fragment in TraverseDialogueFragments(aRoot))
            {
                var speaker = TryGetSpeakerName(fragment);
                var hierarchy = HierarchyBetween(aRoot, fragment);
                var path = TryGetFragmentPath(fragment);

                foreach (var (_, text) in EnumerateVoiceOverTextProxies(fragment))
                {
                    foreach (var culture in aCultures)
                    {
                        var asset = text.VoiceOverReferences[culture];
                        if (asset == null || !asset.IsValid) continue;

                        result.Add(new VoRecord
                        {
                            AssetId = asset.Id,
                            FragmentId = fragment.Id,
                            Culture = culture,
                            SourcePath = asset[ObjectPropertyNames.AbsoluteFilePath] as string,
                            Speaker = speaker,
                            FragmentPath = path,
                            Hierarchy = hierarchy,
                        });
                    }
                }
            }
            return result;
        }

        /// <summary>Display names of the objects strictly between the root and the fragment, top first.</summary>
        private static List<string> HierarchyBetween(ObjectProxy aRoot, ObjectProxy aFragment)
        {
            var names = new List<string>();
            var node = aFragment.GetParent();
            while (node != null && node.IsValid && node.Id != aRoot.Id)
            {
                names.Insert(0, node.GetDisplayName() ?? "");
                node = node.GetParent();
            }
            return names;
        }

        /// <summary>Every voice-over slot under the root for one culture, bound or unbound.</summary>
        internal List<SpreadsheetSlot> CollectSpreadsheetSlots(ObjectProxy aRoot, string aCulture)
        {
            var result = new List<SpreadsheetSlot>();
            if (aRoot == null || string.IsNullOrEmpty(aCulture)) return result;

            foreach (var fragment in TraverseDialogueFragments(aRoot))
            {
                var speaker = TryGetSpeakerName(fragment);
                var hierarchy = HierarchyBetween(aRoot, fragment);
                var path = TryGetFragmentPath(fragment);

                foreach (var (property, text) in EnumerateVoiceOverTextProxies(fragment))
                {
                    var asset = text.VoiceOverReferences[aCulture];
                    VoRecord bound = null;
                    if (asset != null && asset.IsValid)
                    {
                        bound = new VoRecord
                        {
                            AssetId = asset.Id,
                            FragmentId = fragment.Id,
                            Culture = aCulture,
                            SourcePath = asset[ObjectPropertyNames.AbsoluteFilePath] as string,
                            Speaker = speaker,
                            FragmentPath = path,
                            Hierarchy = hierarchy,
                        };
                    }

                    result.Add(new SpreadsheetSlot
                    {
                        FragmentId = fragment.Id,
                        Property = property,
                        Culture = aCulture,
                        FragmentPath = path,
                        Speaker = speaker,
                        FragmentText = text.Texts[aCulture],
                        BoundRecord = bound,
                    });
                }
            }
            return result;
        }

        /// <summary>articy's picker on the Assets tree for choosing where new voice-over assets are imported.</summary>
        internal ObjectProxy PickImportAssetFolder(ObjectProxy aCurrent)
        {
            var picker = new Articy.Api.UI.ObjectPickerDialog
            {
                RootObject = Session.GetSystemFolder(SystemFolderNames.Assets),
                SelectedObject = aCurrent,
                ShowHierarchy = true,
                AllowEmptySelection = false,
                ObjectFilter = o => o != null && o.IsFolder,
                TitleLid = "Pick the asset folder for newly imported voice-overs",
                DescriptionLid = "Brand-new voice-over files for unbound lines are imported into this folder and bound automatically.",
            };
            return picker.ShowDialog() && picker.SelectedObject != null ? picker.SelectedObject : aCurrent;
        }

        internal List<TransferRow> PlanExport(ObjectProxy aRoot, IReadOnlyCollection<string> aCultures, TransferSettings aSettings)
        {
            return VoiceOverTransferCore.PlanExport(CollectVoiceOvers(aRoot, aCultures), aSettings);
        }

        internal List<TransferRow> PlanImport(ObjectProxy aRoot, IReadOnlyCollection<string> aCultures, TransferSettings aSettings)
        {
            var files = Directory.EnumerateFiles(aSettings.Folder, "*", SearchOption.AllDirectories);
            return VoiceOverTransferCore.PlanImport(CollectVoiceOvers(aRoot, aCultures), aSettings, files, SameContent);
        }

        internal SpreadsheetPlan PlanSpreadsheetImport(
            ObjectProxy aRoot,
            string aSpreadsheetPath,
            string aFolder,
            string aTargetCulture,
            bool aOverrideSameContent = false)
        {
            var doc = SpreadsheetReader.Read(aSpreadsheetPath);
            var files = Directory.EnumerateFiles(aFolder, "*", SearchOption.AllDirectories);
            return VoiceOverTransferCore.PlanSpreadsheetImport(
                CollectSpreadsheetSlots(aRoot, aTargetCulture),
                doc,
                aTargetCulture,
                aFolder,
                files,
                SameContent,
                aOverrideSameContent: aOverrideSameContent);
        }

        private static bool SameContent(string aA, string aB)
        {
            try
            {
                if (aB == null || !File.Exists(aB)) return false;
                if (new FileInfo(aA).Length != new FileInfo(aB).Length) return false;
                using var sha = SHA256.Create();
                using var streamA = File.OpenRead(aA);
                using var streamB = File.OpenRead(aB);
                return sha.ComputeHash(streamA).SequenceEqual(sha.ComputeHash(streamB));
            }
            catch
            {
                return false;
            }
        }

        /// <summary>How long the import waits for articy to finish copying a replacement in the background.</summary>
        private const double ReplaceLandTimeoutSeconds = 10;

        /// <summary>
        /// Replaces each chosen asset's file. The new file is first copied to a temporary file named like
        /// the stored file without its tag (articy appends its own), so an exported name such as one with
        /// the main-language suffix stripped never becomes the asset's file name.
        ///
        /// Two articy behaviours, both measured by the self-test on 2026-11-27, shape the rest. articy
        /// silently skips a replacement whose file name and date match the last file it imported for that
        /// asset, so the staged copy always gets the current date. And articy finishes the copy in the
        /// background, up to about a second after WaitForAssetProcessing returns, so each row waits for the
        /// stored file to hold the new audio before it counts as replaced, and the staged copies are kept
        /// until the end. The asset's display name, description and external id are put back afterwards in
        /// case the replacement resets them.
        /// </summary>
        internal (int Replaced, int Failed) RunImport(TransferSettings aSettings, List<TransferRow> aRows)
        {
            int replaced = 0, failed = 0, staging = 0;
            var temp = Path.Combine(Path.GetTempPath(), "Kurisu.VoiceOverImport", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);

            var rows = VoiceOverTransferCore.RowsToApply(aRows).ToList();
            var window = BatchProgressWindow.Open("Import Voice-Overs");

            try
            {
                var summary = RunAssetChangeBatches(
                    rows,
                    aPrepare: row =>
                    {
                        var asset = Session.GetObjectById(row.Record.AssetId);
                        if (asset == null || !asset.IsValid)
                            throw new InvalidOperationException("The voice-over asset no longer exists.");

                        var source = Path.Combine(aSettings.Folder, row.Choice);

                        // One folder per row, so two rows can never share a staged path.
                        var rowFolder = Path.Combine(temp, (staging++).ToString());
                        Directory.CreateDirectory(rowFolder);
                        var staged = Path.Combine(rowFolder, VoiceOverTransferCore.StagedFileName(row.Record, source));
                        File.Copy(source, staged, true);
                        File.SetLastWriteTimeUtc(staged, DateTime.UtcNow);

                        row.Kept = new KeptAssetFields
                        {
                            Source = source,
                            DisplayName = asset.HasProperty(ObjectPropertyNames.DisplayName) ? asset[ObjectPropertyNames.DisplayName] : null,
                            Text = asset.HasProperty(ObjectPropertyNames.Text) ? asset[ObjectPropertyNames.Text] : null,
                            ExternalId = asset.HasProperty(ObjectPropertyNames.ExternalId) ? asset[ObjectPropertyNames.ExternalId] : null,
                        };
                        return new AssetChange<TransferRow> { Item = row, Asset = asset, NewFile = staged };
                    },
                    aFinish: change =>
                    {
                        var row = change.Item;
                        var asset = change.Asset;
                        var kept = (KeptAssetFields)row.Kept;

                        // ChangeAsset can return without error and still leave the old file in place, so the
                        // stored file itself is the only proof that the replacement happened.
                        if (!WaitForStoredContent(asset, kept.Source, ReplaceLandTimeoutSeconds))
                            throw new InvalidOperationException("articy kept the old file: the stored voice-over did not change.");

                        if (kept.DisplayName != null) asset[ObjectPropertyNames.DisplayName] = kept.DisplayName;
                        if (kept.Text != null) asset[ObjectPropertyNames.Text] = kept.Text;
                        if (kept.ExternalId != null) asset[ObjectPropertyNames.ExternalId] = kept.ExternalId;

                        row.Status = TransferStatus.Done;
                        row.Selectable = row.Selected = false;
                        row.Choices = null;
                        row.Detail = "replaced from " + row.Choice + " · now " + Path.GetFileName(asset[ObjectPropertyNames.AbsoluteFilePath] as string ?? "");
                        row.Kept = null;
                        replaced++;
                    },
                    aFailed: (row, reason) =>
                    {
                        row.Status = TransferStatus.Failed;
                        row.Detail = reason;
                        row.Kept = null;
                        failed++;
                    },
                    window,
                    "Replacing voice-over files");

                LastImportTiming = summary.TimingLine(replaced + failed)
                    + (summary.Stopped ? $" Stopped early: {summary.NotStarted} row(s) not started." : "");

                Session.WaitForAssetProcessing(new WaitForAssetProcessingArgs());
                DrainDispatcher();
            }
            finally
            {
                window.Finish();
                try { Directory.Delete(temp, true); } catch { /* articy may still hold a staged file; the temp folder is harmless */ }
            }

            return (replaced, failed);
        }

        /// <summary>
        /// Applies a spreadsheet import plan: replaces existing bound assets via batched ChangeAssets,
        /// and imports + binds brand-new assets for unbound slots via batched ImportAssets into
        /// <paramref name="aTargetAssetFolder"/>, naming each new asset 0x&lt;id&gt;_&lt;culture&gt; right away.
        /// </summary>
        internal (int Replaced, int ImportedNew, int Failed) RunSpreadsheetImport(
            string aFolder,
            List<TransferRow> aRows,
            ObjectProxy aTargetAssetFolder)
        {
            var toApply = VoiceOverTransferCore.RowsToApply(aRows).ToList();
            var replaceRows = toApply.Where(r => r.Action == TransferAction.Replace && r.Record != null).ToList();
            var newRows = toApply.Where(r => r.Action == TransferAction.ImportNew && r.SpreadsheetSlot != null).ToList();

            int replaced = 0, importedNew = 0, failed = 0, staging = 0;
            int totalBatches = 0;
            bool stopped = false;
            int notStarted = 0;

            var temp = Path.Combine(Path.GetTempPath(), "Kurisu.VoiceOverImport", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(temp);

            var window = BatchProgressWindow.Open("Import Voice-Overs");
            var totalClock = System.Diagnostics.Stopwatch.StartNew();

            try
            {
                if (replaceRows.Count > 0)
                {
                    var replaceSummary = RunAssetChangeBatches(
                        replaceRows,
                        aPrepare: row =>
                        {
                            var asset = Session.GetObjectById(row.Record.AssetId);
                            if (asset == null || !asset.IsValid)
                                throw new InvalidOperationException("The voice-over asset no longer exists.");

                            var source = Path.Combine(aFolder, row.Choice);
                            var rowFolder = Path.Combine(temp, (staging++).ToString());
                            Directory.CreateDirectory(rowFolder);
                            var staged = Path.Combine(rowFolder, VoiceOverTransferCore.StagedFileName(row.Record, source));
                            File.Copy(source, staged, true);
                            File.SetLastWriteTimeUtc(staged, DateTime.UtcNow);

                            row.Kept = new KeptAssetFields
                            {
                                Source = source,
                                DisplayName = asset.HasProperty(ObjectPropertyNames.DisplayName) ? asset[ObjectPropertyNames.DisplayName] : null,
                                Text = asset.HasProperty(ObjectPropertyNames.Text) ? asset[ObjectPropertyNames.Text] : null,
                                ExternalId = asset.HasProperty(ObjectPropertyNames.ExternalId) ? asset[ObjectPropertyNames.ExternalId] : null,
                            };
                            return new AssetChange<TransferRow> { Item = row, Asset = asset, NewFile = staged };
                        },
                        aFinish: change =>
                        {
                            var row = change.Item;
                            var asset = change.Asset;
                            var kept = (KeptAssetFields)row.Kept;

                            if (!WaitForStoredContent(asset, kept.Source, ReplaceLandTimeoutSeconds))
                                throw new InvalidOperationException("articy kept the old file: the stored voice-over did not change.");

                            if (kept.DisplayName != null) asset[ObjectPropertyNames.DisplayName] = kept.DisplayName;
                            if (kept.Text != null) asset[ObjectPropertyNames.Text] = kept.Text;
                            if (kept.ExternalId != null) asset[ObjectPropertyNames.ExternalId] = kept.ExternalId;

                            row.Status = TransferStatus.Done;
                            row.Selectable = row.Selected = false;
                            row.Choices = null;
                            row.Detail = "replaced from " + row.Choice + " · now " + Path.GetFileName(asset[ObjectPropertyNames.AbsoluteFilePath] as string ?? "");
                            row.Kept = null;
                            replaced++;
                        },
                        aFailed: (row, reason) =>
                        {
                            row.Status = TransferStatus.Failed;
                            row.Detail = reason;
                            row.Kept = null;
                            failed++;
                        },
                        window,
                        "Replacing existing voice-overs");

                    totalBatches += replaceSummary.Batches;
                    if (replaceSummary.Stopped)
                    {
                        stopped = true;
                        notStarted = replaceSummary.NotStarted + newRows.Count;
                    }
                }

                if (!stopped && newRows.Count > 0)
                {
                    if (aTargetAssetFolder == null || !aTargetAssetFolder.IsValid)
                    {
                        foreach (var row in newRows)
                        {
                            row.Status = TransferStatus.Failed;
                            row.Detail = "No valid target asset folder was selected.";
                            failed++;
                        }
                    }
                    else
                    {
                        var (impDone, impFailed, impBatches, impStopped, impNotStarted) =
                            RunNewAssetImportBatches(newRows, aFolder, aTargetAssetFolder, temp, ref staging, window);
                        importedNew += impDone;
                        failed += impFailed;
                        totalBatches += impBatches;
                        if (impStopped)
                        {
                            stopped = true;
                            notStarted += impNotStarted;
                        }
                    }
                }

                totalClock.Stop();
                int attempted = replaced + importedNew + failed;
                LastImportTiming = (totalBatches == 0 || attempted == 0
                        ? "No files were changed."
                        : $"{attempted} file(s) in {totalBatches} batch(es), {totalClock.Elapsed.TotalSeconds:0.0} s, about {totalClock.Elapsed.TotalSeconds / attempted:0.00} s per file.")
                    + (stopped ? $" Stopped early: {notStarted} row(s) not started." : "");

                Session.WaitForAssetProcessing(new WaitForAssetProcessingArgs());
                DrainDispatcher();
            }
            finally
            {
                window.Finish();
                try { Directory.Delete(temp, true); } catch { /* articy may still hold a staged file; the temp folder is harmless */ }
            }

            return (replaced, importedNew, failed);
        }

        private sealed class PreparedNewAsset
        {
            public TransferRow Row;
            public ObjectProxy Fragment;
            public TextProxy TextProxy;
            public string Culture;
            public string Source;
            public string StagedPath;
            public string PlannedBase;
            public string PlannedDisplay;
            public string FullDescription;
        }

        private (int Imported, int Failed, int Batches, bool Stopped, int NotStarted) RunNewAssetImportBatches(
            IReadOnlyList<TransferRow> aRows,
            string aFolder,
            ObjectProxy aTargetAssetFolder,
            string aTempRoot,
            ref int aStagingIndex,
            BatchProgressWindow aWindow)
        {
            int imported = 0, failed = 0, batches = 0, done = 0;
            bool stopped = false;
            int notStarted = 0;
            int total = aRows.Count;
            int batchCount = (total + ChangeBatchSize - 1) / ChangeBatchSize;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            const string phase = "Importing new voice-overs";

            for (int start = 0; start < total; start += ChangeBatchSize)
            {
                DrainDispatcher();
                if (aWindow.StopRequested)
                {
                    stopped = true;
                    notStarted = total - start;
                    break;
                }

                int batchNumber = start / ChangeBatchSize + 1;
                var slice = aRows.Skip(start).Take(ChangeBatchSize).ToList();
                var prepared = new List<PreparedNewAsset>();

                foreach (var row in slice)
                {
                    try
                    {
                        var slot = row.SpreadsheetSlot;
                        var fragment = Session.GetObjectById(slot.FragmentId);
                        if (fragment == null || !fragment.IsValid)
                            throw new InvalidOperationException("The dialogue fragment no longer exists.");
                        if (fragment[slot.Property] is not TextProxy text)
                            throw new InvalidOperationException($"{slot.Property} is no longer a voice-over text.");

                        var existing = text.VoiceOverReferences[slot.Culture];
                        if (existing != null && existing.IsValid)
                            throw new InvalidOperationException("A voice-over asset is already bound to this slot.");

                        var source = Path.Combine(aFolder, row.Choice);
                        if (!File.Exists(source))
                            throw new FileNotFoundException("The audio file no longer exists on disk.", source);

                        var rowFolder = Path.Combine(aTempRoot, (aStagingIndex++).ToString());
                        Directory.CreateDirectory(rowFolder);
                        var stagedName = VoiceOverTransferCore.StagedNewFileName(slot, source);
                        var staged = Path.Combine(rowFolder, stagedName);
                        File.Copy(source, staged, true);
                        File.SetLastWriteTimeUtc(staged, DateTime.UtcNow);

                        var plannedBase = VoiceOverTransferCore.NewAssetBaseName(slot.FragmentId, slot.Culture);
                        var fullDescription = text.Texts[slot.Culture] ?? "";
                        var plannedDisplay = GetAssetDisplayName(fragment, slot.Culture, plannedBase, TruncateText(fullDescription, 3));

                        prepared.Add(new PreparedNewAsset
                        {
                            Row = row,
                            Fragment = fragment,
                            TextProxy = text,
                            Culture = slot.Culture,
                            Source = source,
                            StagedPath = staged,
                            PlannedBase = plannedBase,
                            PlannedDisplay = plannedDisplay,
                            FullDescription = fullDescription,
                        });
                    }
                    catch (Exception ex)
                    {
                        row.Status = TransferStatus.Failed;
                        row.Detail = ex.Message;
                        failed++;
                    }
                }

                aWindow.Report(phase, done, total, $"Batch {batchNumber} of {batchCount}");

                List<ObjectProxy> createdAssets = null;
                if (prepared.Count > 0)
                {
                    try
                    {
                        var infos = prepared
                            .Select(p => new ImportAssetInfo(p.StagedPath, p.PlannedDisplay, null))
                            .ToList();
                        createdAssets = Session.ImportAssets(new ImportAssetsFromInfoArgs(aTargetAssetFolder, infos));
                        Session.WaitForAssetProcessing(new WaitForAssetProcessingArgs());
                    }
                    catch (Exception ex)
                    {
                        foreach (var item in prepared)
                        {
                            item.Row.Status = TransferStatus.Failed;
                            item.Row.Detail = "articy refused the import batch: " + ex.Message;
                            failed++;
                        }
                        prepared.Clear();
                    }
                }

                var unusedAssets = (createdAssets ?? new List<ObjectProxy>())
                    .Where(a => a != null && a.IsValid)
                    .ToList();
                bool positionalSafe = createdAssets != null && createdAssets.Count == prepared.Count;

                for (int i = 0; i < prepared.Count; i++)
                {
                    var item = prepared[i];
                    try
                    {
                        ObjectProxy asset = null;
                        if (positionalSafe && createdAssets[i] != null && createdAssets[i].IsValid)
                        {
                            asset = createdAssets[i];
                            unusedAssets.Remove(asset);
                        }
                        else
                        {
                            asset = unusedAssets.FirstOrDefault(a =>
                            {
                                var stored = Path.GetFileNameWithoutExtension(a[ObjectPropertyNames.AbsoluteFilePath] as string ?? "");
                                return string.Equals(VoiceOverTransferCore.SplitTag(stored).Base, item.PlannedBase, StringComparison.OrdinalIgnoreCase);
                            });
                            if (asset != null)
                                unusedAssets.Remove(asset);
                        }

                        if (asset == null || !asset.IsValid)
                            throw new InvalidOperationException("articy did not return a valid asset for this file.");

                        if (!WaitForStoredName(asset, item.PlannedBase, ReplaceLandTimeoutSeconds))
                            throw new InvalidOperationException("articy imported the asset under an unexpected file name.");

                        if (!WaitForStoredContent(asset, item.Source, ReplaceLandTimeoutSeconds))
                            throw new InvalidOperationException("the imported asset file does not match the source audio.");

                        SetAudioAssetText(asset, item.PlannedDisplay, item.FullDescription);
                        SetAudioAssetExternalID(asset, Path.GetFileNameWithoutExtension(item.Source));

                        Session.SuspendLocaStateHandling();
                        try
                        {
                            item.TextProxy.VoiceOverReferences[item.Culture] = asset;
                        }
                        finally
                        {
                            Session.ResumeLocaStateHandling();
                        }

                        var bound = item.TextProxy.VoiceOverReferences[item.Culture];
                        if (bound == null || bound.Id != asset.Id)
                            throw new InvalidOperationException("articy imported the asset but did not keep the binding.");

                        item.Row.Status = TransferStatus.Done;
                        item.Row.Selectable = item.Row.Selected = false;
                        item.Row.Choices = null;
                        item.Row.Detail = "imported and bound from " + item.Row.Choice + " · now " + Path.GetFileName(asset[ObjectPropertyNames.AbsoluteFilePath] as string ?? "");
                        imported++;
                    }
                    catch (Exception ex)
                    {
                        item.Row.Status = TransferStatus.Failed;
                        item.Row.Detail = ex.Message;
                        failed++;
                    }
                }

                batches++;
                done += slice.Count;
                aWindow.Report(phase, done, total, $"Batch {batchNumber} of {batchCount} done, {clock.Elapsed.TotalSeconds:0} s so far");
            }

            return (imported, failed, batches, stopped, notStarted);
        }

        /// <summary>How the last import went in time, for the window's summary line.</summary>
        internal string LastImportTiming { get; private set; }

        /// <summary>The asset fields an import puts back after the replacement, and the file it came from.</summary>
        private sealed class KeptAssetFields
        {
            public string Source;
            public object DisplayName;
            public object Text;
            public object ExternalId;
        }

        /// <summary>
        /// Waits until the asset's stored file holds the expected audio, letting articy's dispatcher run
        /// between checks so its background copy can finish. Returns false if it has not arrived in time.
        /// </summary>
        private bool WaitForStoredContent(ObjectProxy aAsset, string aExpected, double aTimeoutSeconds)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (true)
            {
                if (aAsset[ObjectPropertyNames.AbsoluteFilePath] is string stored && SameContent(stored, aExpected))
                    return true;
                if (clock.Elapsed.TotalSeconds >= aTimeoutSeconds)
                    return false;
                DrainDispatcher();
                System.Threading.Thread.Sleep(200);
            }
        }
    }
}
