using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;
using Kurisu.VoiceOverTools.Core;
using static Kurisu.VoiceOverTools.Tests.Program;

namespace Kurisu.VoiceOverTools.Tests
{
    /// <summary>
    /// Synthetic tests for SpreadsheetReader (.xlsx and .csv) and PlanSpreadsheetImport:
    /// strict LocaId-only matching, Replace vs New asset separation, manual conflict dropdowns
    /// for missing files, language mismatch warnings, script-drift warnings, shared assets,
    /// and a 120-slot mixed scenario.
    /// </summary>
    internal static class SpreadsheetImportTests
    {
        public static void Run()
        {
            XlsxReaderSharedAndInlineStrings();
            XlsxReaderWorksWhileFileLockedByWriter();
            CsvReaderCommaAndSemicolon();
            StrictLocaIdRejectsTechnicalName();
            ReplaceAndNewAssetTransparency();
            MissingFileOffersUnmatchedDropdown();
            MissingFileWithNoLeftoversIsMissing();
            LanguageMismatchWarning();
            ScriptDriftKeepsTickedWithWarning();
            DuplicateRowsSubfoldersFormatAndEmpty();
            BareLocaIdPropertyConflictAndSubfolderPath();
            SharedAssetSameVsDifferentFiles();
            MixedScaleScenario();
        }

        private static void WriteFile(string aFolder, string aRelative, string aContent = "audio-bytes")
        {
            var path = Path.Combine(aFolder, aRelative);
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            File.WriteAllText(path, aContent, new UTF8Encoding(false));
        }

        private static SpreadsheetSlot BoundSlot(
            Store aStore,
            ulong aFragmentId,
            string aCulture,
            string aText,
            string aProperty = "Text",
            string aExtension = ".mp3",
            string aPath = "Flow / Act 1 / Line")
        {
            var baseName = $"{VoiceOverTransferCore.FormatFragmentId(aFragmentId)}_{aCulture}";
            var rec = aStore.Add(baseName, aCulture, aExtension, aFragment: aFragmentId);
            return new SpreadsheetSlot
            {
                FragmentId = aFragmentId,
                Property = aProperty,
                Culture = aCulture,
                FragmentPath = aPath,
                Speaker = "SpeakerA",
                FragmentText = aText,
                BoundRecord = rec,
            };
        }

        private static SpreadsheetSlot UnboundSlot(
            ulong aFragmentId,
            string aCulture,
            string aText,
            string aProperty = "Text",
            string aPath = "Flow / Act 1 / Unbound")
        {
            return new SpreadsheetSlot
            {
                FragmentId = aFragmentId,
                Property = aProperty,
                Culture = aCulture,
                FragmentPath = aPath,
                Speaker = "SpeakerB",
                FragmentText = aText,
                BoundRecord = null,
            };
        }

        /// <summary>Builds a minimal real .xlsx file with shared strings and sparse cell refs.</summary>
        private static string WriteXlsx(string aPath, string aSheetName, List<string[]> aRows, bool aUseInlineStrings = false, string aExtraSheetBefore = null)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(aPath));
            var mainNs = XNamespace.Get("http://schemas.openxmlformats.org/spreadsheetml/2006/main");
            var relNs = XNamespace.Get("http://schemas.openxmlformats.org/officeDocument/2006/relationships");
            var pkgRelNs = XNamespace.Get("http://schemas.openxmlformats.org/package/2006/relationships");

            var shared = new List<string>();
            var sharedIdx = new Dictionary<string, int>();
            int GetShared(string s)
            {
                if (!sharedIdx.TryGetValue(s, out var idx))
                {
                    idx = shared.Count;
                    shared.Add(s);
                    sharedIdx[s] = idx;
                }
                return idx;
            }

            string ColName(int idx)
            {
                var sb = new StringBuilder();
                int n = idx + 1;
                while (n > 0)
                {
                    n--;
                    sb.Insert(0, (char)('A' + (n % 26)));
                    n /= 26;
                }
                return sb.ToString();
            }

            XDocument BuildSheet(List<string[]> rows)
            {
                var sheetData = new XElement(mainNs + "sheetData");
                for (int r = 0; r < rows.Count; r++)
                {
                    var rowEl = new XElement(mainNs + "row", new XAttribute("r", r + 1));
                    for (int c = 0; c < rows[r].Length; c++)
                    {
                        var val = rows[r][c];
                        if (val == null) continue; // deliberate sparse gap
                        var cellRef = ColName(c) + (r + 1);
                        if (aUseInlineStrings)
                        {
                            rowEl.Add(new XElement(mainNs + "c",
                                new XAttribute("r", cellRef),
                                new XAttribute("t", "inlineStr"),
                                new XElement(mainNs + "is", new XElement(mainNs + "t", val))));
                        }
                        else
                        {
                            rowEl.Add(new XElement(mainNs + "c",
                                new XAttribute("r", cellRef),
                                new XAttribute("t", "s"),
                                new XElement(mainNs + "v", GetShared(val))));
                        }
                    }
                    sheetData.Add(rowEl);
                }
                return new XDocument(new XElement(mainNs + "worksheet", sheetData));
            }

            using var fs = File.Create(aPath);
            using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

            void AddXml(string entryName, XDocument doc)
            {
                var entry = zip.CreateEntry(entryName);
                using var s = entry.Open();
                doc.Save(s);
            }

            var sheetsEl = new XElement(mainNs + "sheets");
            var relsEl = new XElement(pkgRelNs + "Relationships");
            int sid = 1;

            if (!string.IsNullOrEmpty(aExtraSheetBefore))
            {
                sheetsEl.Add(new XElement(mainNs + "sheet",
                    new XAttribute("name", aExtraSheetBefore),
                    new XAttribute("sheetId", sid),
                    new XAttribute(relNs + "id", $"rId{sid}")));
                relsEl.Add(new XElement(pkgRelNs + "Relationship",
                    new XAttribute("Id", $"rId{sid}"),
                    new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet"),
                    new XAttribute("Target", $"worksheets/sheet{sid}.xml")));
                AddXml($"xl/worksheets/sheet{sid}.xml", BuildSheet(new List<string[]> { new[] { "Notes" }, new[] { "Cover page" } }));
                sid++;
            }

            sheetsEl.Add(new XElement(mainNs + "sheet",
                new XAttribute("name", aSheetName),
                new XAttribute("sheetId", sid),
                new XAttribute(relNs + "id", $"rId{sid}")));
            relsEl.Add(new XElement(pkgRelNs + "Relationship",
                new XAttribute("Id", $"rId{sid}"),
                new XAttribute("Type", "http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet"),
                new XAttribute("Target", $"worksheets/sheet{sid}.xml")));
            AddXml($"xl/worksheets/sheet{sid}.xml", BuildSheet(aRows));

            AddXml("xl/workbook.xml", new XDocument(new XElement(mainNs + "workbook", sheetsEl)));
            AddXml("xl/_rels/workbook.xml.rels", new XDocument(relsEl));

            if (!aUseInlineStrings)
            {
                var sst = new XElement(mainNs + "sst", shared.Select(s => new XElement(mainNs + "si", new XElement(mainNs + "t", s))));
                AddXml("xl/sharedStrings.xml", new XDocument(sst));
            }

            return aPath;
        }

        private static void XlsxReaderSharedAndInlineStrings()
        {
            var dir = Temp("sheet_xlsx");
            var rows = new List<string[]>
            {
                new[] { "Property", "Speaker", "Spoken Text\nGreek (el)", "Audio Filename (New)", null, "Technical Name", "LocaId" },
                new[] { "Text", "Hero", "Καλημέρα κόσμε!", "hero_01.mp3", null, "DFr_0001", "0x010000000000040F.Text" },
                new[] { "Text", "Hero", "Πάμε!", "", null, "DFr_0002", "0x0100000000000410.Text" },
            };

            var p1 = WriteXlsx(Path.Combine(dir, "shared.xlsx"), "Voiceover Export", rows, aUseInlineStrings: false, aExtraSheetBefore: "Overview");
            var d1 = SpreadsheetReader.Read(p1);
            Equal("Voiceover Export", d1.SheetName, "xlsx prefers Voiceover Export over cover sheet");
            Equal("el", d1.DetectedCulture, "xlsx extracts culture from multiline Spoken Text header");
            Equal(2, d1.Entries.Count, "xlsx reads both rows");
            Equal((ulong?)0x010000000000040FUL, d1.Entries[0].FragmentId, "xlsx parses LocaId hex");
            Equal("Text", d1.Entries[0].EffectiveProperty, "xlsx parses LocaId property");
            Equal("hero_01.mp3", d1.Entries[0].AudioFilename, "xlsx reads Audio Filename (New)");
            Equal("Καλημέρα κόσμε!", d1.Entries[0].SpokenText, "xlsx preserves Greek Unicode");

            var p2 = WriteXlsx(Path.Combine(dir, "inline.xlsx"), "Lines", rows, aUseInlineStrings: true);
            var d2 = SpreadsheetReader.Read(p2);
            Equal("Lines", d2.SheetName, "xlsx falls back to first sheet with LocaId");
            Equal("hero_01.mp3", d2.Entries[0].AudioFilename, "xlsx inline strings work");
        }

        private static void XlsxReaderWorksWhileFileLockedByWriter()
        {
            var dir = Temp("sheet_locked");
            var p = WriteXlsx(Path.Combine(dir, "open_in_excel.xlsx"), "Voiceover Export", new List<string[]>
            {
                new[] { "LocaId", "Audio Filename (New)" },
                new[] { "0x0100000000000500.Text", "clip.mp3" },
            });

            // Simulate Excel holding a read/write handle while allowing shared reads.
            using var lockHandle = new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
            var doc = SpreadsheetReader.Read(p);
            Equal(1, doc.Entries.Count, "xlsx readable while open in another app");
        }

        private static void CsvReaderCommaAndSemicolon()
        {
            var dir = Temp("sheet_csv");
            var commaPath = Path.Combine(dir, "comma.csv");
            File.WriteAllText(commaPath,
                "Property,Speaker,\"Spoken Text\nEnglish (en-US)\",Audio Filename (New),LocaId\r\n" +
                "Text,Hero,\"Hello, \"\"world\"\"!\",hello.wav,0x0100000000000601.Text\r\n",
                new UTF8Encoding(true));

            var d1 = SpreadsheetReader.Read(commaPath);
            Equal("en-US", d1.DetectedCulture, "csv extracts regional culture");
            Equal("Hello, \"world\"!", d1.Entries[0].SpokenText, "csv unescapes doubled quotes");
            Equal("hello.wav", d1.Entries[0].AudioFilename, "csv filename");

            var semiPath = Path.Combine(dir, "semi.csv");
            File.WriteAllText(semiPath,
                "LocaId;Audio Filename;Spoken Text (de)\n0x0100000000000602.Text;hallo.mp3;Guten Tag\n",
                Encoding.UTF8);

            var d2 = SpreadsheetReader.Read(semiPath);
            Equal("de", d2.DetectedCulture, "semicolon csv detects culture");
            Equal("hallo.mp3", d2.Entries[0].AudioFilename, "semicolon csv reads filename");
        }

        private static void StrictLocaIdRejectsTechnicalName()
        {
            var store = new Store(Temp("ss_tech_src"));
            var slot = BoundSlot(store, 0x0100000000000700, "el", "Line one");
            var folder = Temp("ss_tech_in");
            WriteFile(folder, "take1.mp3", "new-audio");

            var doc = new SpreadsheetDocument
            {
                Entries = new List<SpreadsheetEntry>
                {
                    new SpreadsheetEntry { RowNumber = 2, RawLocaId = "DFr_52353807", FragmentId = null, AudioFilename = "take1.mp3" },
                },
            };

            var plan = VoiceOverTransferCore.PlanSpreadsheetImport(new[] { slot }, doc, "el", folder, Directory.EnumerateFiles(folder), SameContent);
            Check(plan.Rows.All(r => r.Status == TransferStatus.NoMatch), "technical name never matches");
            Equal(0, VoiceOverTransferCore.RowsToApply(plan.Rows).Count(), "technical name produces nothing to apply");
        }

        private static void ReplaceAndNewAssetTransparency()
        {
            var store = new Store(Temp("ss_mix_src"));
            var slotReplace = BoundSlot(store, 0x0100000000000801, "el", "Changed line");
            var slotSameDiffName = BoundSlot(store, 0x0100000000000802, "el", "Same content different name");
            var slotUnchanged = BoundSlot(store, 0x0100000000000805, "el", "Same content same name");
            var slotNew = UnboundSlot(0x0100000000000803, "el", "Brand new line");

            var folder = Temp("ss_mix_in");
            WriteFile(folder, "actor_changed.mp3", "updated-audio-content");
            File.Copy(slotSameDiffName.BoundRecord.SourcePath, Path.Combine(folder, "actor_same.mp3"));
            File.Copy(slotUnchanged.BoundRecord.SourcePath, Path.Combine(folder, "0x0100000000000805_el.mp3"));
            WriteFile(folder, "actor_new.mp3", "brand-new-audio");

            var doc = new SpreadsheetDocument
            {
                DetectedCulture = "el",
                Entries = new List<SpreadsheetEntry>
                {
                    new SpreadsheetEntry { RowNumber = 2, RawLocaId = "0x0100000000000801.Text", FragmentId = 0x0100000000000801, LocaIdProperty = "Text", AudioFilename = "actor_changed.mp3", SpokenText = "Changed line" },
                    new SpreadsheetEntry { RowNumber = 3, RawLocaId = "0x0100000000000802.Text", FragmentId = 0x0100000000000802, LocaIdProperty = "Text", AudioFilename = "actor_same.mp3", SpokenText = "Same content different name" },
                    new SpreadsheetEntry { RowNumber = 4, RawLocaId = "0x0100000000000805.Text", FragmentId = 0x0100000000000805, LocaIdProperty = "Text", AudioFilename = "0x0100000000000805_el.mp3", SpokenText = "Same content same name" },
                    new SpreadsheetEntry { RowNumber = 5, RawLocaId = "0x0100000000000803.Text", FragmentId = 0x0100000000000803, LocaIdProperty = "Text", AudioFilename = "actor_new.mp3", SpokenText = "Brand new line" },
                    new SpreadsheetEntry { RowNumber = 6, RawLocaId = "0x0100000000000804.Text", FragmentId = 0x0100000000000804, LocaIdProperty = "Text", AudioFilename = "", SpokenText = "Blank filename" },
                },
            };

            var slots = new[] { slotReplace, slotSameDiffName, slotUnchanged, slotNew };
            var plan = VoiceOverTransferCore.PlanSpreadsheetImport(
                slots, doc, "el", folder, Directory.EnumerateFiles(folder), SameContent, aOverrideSameContent: false);

            Equal(null, plan.LanguageWarning, "matching language has no warning");
            Equal(1, plan.BlankFilenameRows, "blank filename row counted and ignored");
            Equal(0, plan.ScriptDriftCount, "identical texts have zero drift");

            var rReplace = plan.Rows.Single(r => r.SpreadsheetSlot?.FragmentId == 0x0100000000000801);
            Equal(TransferStatus.Ready, rReplace.Status, "replace row ready");
            Equal(TransferAction.Replace, rReplace.Action, "replace action");
            Equal("Replace", rReplace.StatusText, "replace status label");
            Check(rReplace.Selected, "replace row ticked");

            var rSameDiff = plan.Rows.Single(r => r.SpreadsheetSlot?.FragmentId == 0x0100000000000802);
            Equal(TransferStatus.SameContent, rSameDiff.Status, "identical bytes with different name is SameContent");
            Equal("Same audio", rSameDiff.StatusText, "SameContent status label");
            Check(rSameDiff.Selectable, "SameContent is selectable for override");
            Check(!rSameDiff.Selected, "SameContent unticked when override option is off");

            var rUnchanged = plan.Rows.Single(r => r.SpreadsheetSlot?.FragmentId == 0x0100000000000805);
            Equal(TransferStatus.Unchanged, rUnchanged.Status, "identical bytes AND matching base name is Unchanged");
            Check(!rUnchanged.Selectable && !rUnchanged.Selected, "Unchanged is not selectable");

            var rNew = plan.Rows.Single(r => r.SpreadsheetSlot?.FragmentId == 0x0100000000000803);
            Equal(TransferStatus.Ready, rNew.Status, "new asset row ready");
            Equal(TransferAction.ImportNew, rNew.Action, "new asset action");
            Equal("New asset", rNew.StatusText, "new asset status label");
            Check(rNew.Title.Contains("0x0100000000000803_el.mp3 (new)"), "new asset title names planned file");
            Check(rNew.Selected, "new asset row ticked");

            Equal(2, VoiceOverTransferCore.RowsToApply(plan.Rows).Count(), "RowsToApply includes Replace + New asset when Same audio unticked");

            // Manual tick on Same audio includes it in RowsToApply
            rSameDiff.Selected = true;
            Equal(3, VoiceOverTransferCore.RowsToApply(plan.Rows).Count(), "manually ticking Same audio includes it in RowsToApply");

            // Pre-ticking via override option ticks Same audio automatically, leaving Unchanged untouched
            var planOverride = VoiceOverTransferCore.PlanSpreadsheetImport(
                slots, doc, "el", folder, Directory.EnumerateFiles(folder), SameContent, aOverrideSameContent: true);
            Check(planOverride.Rows.Single(r => r.SpreadsheetSlot?.FragmentId == 0x0100000000000802).Selected, "override option pre-ticks Same audio");
            Check(!planOverride.Rows.Single(r => r.SpreadsheetSlot?.FragmentId == 0x0100000000000805).Selected, "override option leaves true Unchanged untouched");
            Equal(3, VoiceOverTransferCore.RowsToApply(planOverride.Rows).Count(), "override plan applies Replace + New + Same audio");

            Equal("0x0100000000000803_el.mp3", VoiceOverTransferCore.StagedNewFileName(slotNew, "actor_new.mp3"), "staged new file name");
        }

        private static void MissingFileOffersUnmatchedDropdown()
        {
            var store = new Store(Temp("ss_typo_src"));
            var s1 = BoundSlot(store, 0x0100000000000901, "el", "Line one");
            var s2 = UnboundSlot(0x0100000000000902, "el", "Line two");
            var folder = Temp("ss_typo_in");
            WriteFile(folder, "actual_spelled_right.mp3", "audio-1");
            WriteFile(folder, "shortened_name.mp3", "audio-2");

            var doc = new SpreadsheetDocument
            {
                Entries = new List<SpreadsheetEntry>
                {
                    new SpreadsheetEntry { RowNumber = 2, RawLocaId = "0x0100000000000901.Text", FragmentId = 0x0100000000000901, LocaIdProperty = "Text", AudioFilename = "typo_in_sheet.mp3" },
                    new SpreadsheetEntry { RowNumber = 3, RawLocaId = "0x0100000000000902.Text", FragmentId = 0x0100000000000902, LocaIdProperty = "Text", AudioFilename = "long_name_in_sheet.mp3" },
                },
            };

            var plan = VoiceOverTransferCore.PlanSpreadsheetImport(
                new[] { s1, s2 }, doc, "el", folder, Directory.EnumerateFiles(folder), SameContent);

            var r1 = plan.Rows.Single(r => r.SpreadsheetSlot?.FragmentId == 0x0100000000000901);
            var r2 = plan.Rows.Single(r => r.SpreadsheetSlot?.FragmentId == 0x0100000000000902);

            Equal(TransferStatus.Conflict, r1.Status, "typo on replace is conflict");
            Equal("Conflict (replace)", r1.StatusText, "typo on replace status label");
            Equal(VoiceOverTransferCore.SkipChoice, r1.Choice, "typo starts skipped");
            Equal(3, r1.Choices.Count, "dropdown offers skip plus the 2 unmatched files");

            Equal(TransferStatus.Conflict, r2.Status, "typo on new is conflict");
            Equal("Conflict (new)", r2.StatusText, "typo on new status label");
            Equal(0, VoiceOverTransferCore.RowsToApply(plan.Rows).Count(), "neither applies while left on skip");

            // Manual resolution via dropdown
            r1.Choice = "actual_spelled_right.mp3";
            r2.Choice = "shortened_name.mp3";
            Equal(2, VoiceOverTransferCore.RowsToApply(plan.Rows).Count(), "both apply once manually picked");
        }

        private static void MissingFileWithNoLeftoversIsMissing()
        {
            var store = new Store(Temp("ss_miss_src"));
            var s1 = BoundSlot(store, 0x0100000000000910, "el", "Line");
            var folder = Temp("ss_miss_in");
            var doc = new SpreadsheetDocument
            {
                Entries = new List<SpreadsheetEntry>
                {
                    new SpreadsheetEntry { RowNumber = 2, RawLocaId = "0x0100000000000910.Text", FragmentId = 0x0100000000000910, LocaIdProperty = "Text", AudioFilename = "gone.mp3" },
                },
            };

            var plan = VoiceOverTransferCore.PlanSpreadsheetImport(new[] { s1 }, doc, "el", folder, Directory.EnumerateFiles(folder), SameContent);
            var r = plan.Rows.Single();
            Equal(TransferStatus.Missing, r.Status, "missing file with no leftovers is Missing");
            Equal("Missing (replace)", r.StatusText, "missing status shows replace action");
            Check(!r.HasChoices, "no empty dropdown shown");
        }

        private static void LanguageMismatchWarning()
        {
            var store = new Store(Temp("ss_lang_src"));
            var slot = BoundSlot(store, 0x0100000000000920, "en", "Hello");
            var folder = Temp("ss_lang_in");
            WriteFile(folder, "line.mp3", "greek-audio");

            var doc = new SpreadsheetDocument
            {
                DetectedCulture = "el",
                Entries = new List<SpreadsheetEntry>
                {
                    new SpreadsheetEntry { RowNumber = 2, RawLocaId = "0x0100000000000920.Text", FragmentId = 0x0100000000000920, LocaIdProperty = "Text", AudioFilename = "line.mp3" },
                },
            };

            var plan = VoiceOverTransferCore.PlanSpreadsheetImport(new[] { slot }, doc, "en", folder, Directory.EnumerateFiles(folder), SameContent);
            Check(!string.IsNullOrEmpty(plan.LanguageWarning), "mismatched header culture raises LanguageWarning");
            Check(plan.LanguageWarning.Contains("el") && plan.LanguageWarning.Contains("en"), "warning names both cultures");
        }

        private static void ScriptDriftKeepsTickedWithWarning()
        {
            var store = new Store(Temp("ss_drift_src"));
            var sSameNorm = BoundSlot(store, 0x0100000000000930, "el", "Wait… “really”?\nYes!");
            var sChanged = BoundSlot(store, 0x0100000000000931, "el", "Completely rewritten dialogue line.");
            var folder = Temp("ss_drift_in");
            WriteFile(folder, "a.mp3", "audio-a");
            WriteFile(folder, "b.mp3", "audio-b");

            var doc = new SpreadsheetDocument
            {
                DetectedCulture = "el",
                Entries = new List<SpreadsheetEntry>
                {
                    new SpreadsheetEntry { RowNumber = 2, RawLocaId = "0x0100000000000930.Text", FragmentId = 0x0100000000000930, LocaIdProperty = "Text", AudioFilename = "a.mp3", SpokenText = "Wait...  \"really\"? Yes!" },
                    new SpreadsheetEntry { RowNumber = 3, RawLocaId = "0x0100000000000931.Text", FragmentId = 0x0100000000000931, LocaIdProperty = "Text", AudioFilename = "b.mp3", SpokenText = "Old original dialogue line." },
                },
            };

            var plan = VoiceOverTransferCore.PlanSpreadsheetImport(
                new[] { sSameNorm, sChanged }, doc, "el", folder, Directory.EnumerateFiles(folder), SameContent);

            Equal(1, plan.ScriptDriftCount, "only real text change triggers drift");

            var rNorm = plan.Rows.Single(r => r.SpreadsheetSlot?.FragmentId == 0x0100000000000930);
            Check(!rNorm.HasScriptDrift, "punctuation/ellipsis/whitespace normalization avoids false drift");

            var rDrift = plan.Rows.Single(r => r.SpreadsheetSlot?.FragmentId == 0x0100000000000931);
            Equal(TransferStatus.Ready, rDrift.Status, "drifted row stays Ready");
            Check(rDrift.Selected, "drifted row stays ticked");
            Check(rDrift.HasScriptDrift, "drifted row flagged");
            Check(rDrift.Detail.Contains("Warning: line text in articy differs"), "drifted row warns in Detail");
        }

        private static void DuplicateRowsSubfoldersFormatAndEmpty()
        {
            var store = new Store(Temp("ss_edge_src"));
            var sFmt = BoundSlot(store, 0x0100000000000940, "el", "Format check", aExtension: ".mp3");
            var sEmpty = UnboundSlot(0x0100000000000941, "el", "Empty file");
            var sDup = BoundSlot(store, 0x0100000000000942, "el", "Dup sub");
            var sIdent = BoundSlot(store, 0x0100000000000943, "el", "Identical sub");

            var folder = Temp("ss_edge_in");
            WriteFile(folder, "wrong.wav", "wav-audio");
            WriteFile(folder, "zero.mp3", "");
            WriteFile(folder, "sub1/dup.mp3", "take-one");
            WriteFile(folder, "sub2/dup.mp3", "take-two");
            WriteFile(folder, "copy1/same.mp3", "exact-same-bytes");
            WriteFile(folder, "copy2/same.mp3", "exact-same-bytes");

            var doc = new SpreadsheetDocument
            {
                Entries = new List<SpreadsheetEntry>
                {
                    new SpreadsheetEntry { RowNumber = 2, RawLocaId = "0x0100000000000940.Text", FragmentId = 0x0100000000000940, LocaIdProperty = "Text", AudioFilename = "wrong.wav" },
                    new SpreadsheetEntry { RowNumber = 3, RawLocaId = "0x0100000000000941.Text", FragmentId = 0x0100000000000941, LocaIdProperty = "Text", AudioFilename = "zero.mp3" },
                    new SpreadsheetEntry { RowNumber = 4, RawLocaId = "0x0100000000000942.Text", FragmentId = 0x0100000000000942, LocaIdProperty = "Text", AudioFilename = "dup.mp3" },
                    new SpreadsheetEntry { RowNumber = 5, RawLocaId = "0x0100000000000943.Text", FragmentId = 0x0100000000000943, LocaIdProperty = "Text", AudioFilename = "same.mp3" },
                },
            };

            var plan = VoiceOverTransferCore.PlanSpreadsheetImport(
                new[] { sFmt, sEmpty, sDup, sIdent }, doc, "el", folder, Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories), SameContent);

            Equal(TransferStatus.Conflict, plan.Rows.Single(r => r.SpreadsheetSlot?.FragmentId == 0x0100000000000940).Status, "format mismatch is conflict");
            Equal(TransferStatus.Conflict, plan.Rows.Single(r => r.SpreadsheetSlot?.FragmentId == 0x0100000000000941).Status, "0-byte file is conflict");
            Equal(TransferStatus.Conflict, plan.Rows.Single(r => r.SpreadsheetSlot?.FragmentId == 0x0100000000000942).Status, "two differing files with same name is conflict");
            Equal(TransferStatus.Ready, plan.Rows.Single(r => r.SpreadsheetSlot?.FragmentId == 0x0100000000000943).Status, "two identical copies in subfolders collapse cleanly");
        }

        private static void BareLocaIdPropertyConflictAndSubfolderPath()
        {
            var store = new Store(Temp("ss_prop_src"));
            var singleProp = BoundSlot(store, 0x0100000000000945, "el", "Single prop", aProperty: "Text");
            var multiProp1 = BoundSlot(store, 0x0100000000000946, "el", "Multi text", aProperty: "Text");
            var multiProp2 = BoundSlot(store, 0x0100000000000946, "el", "Multi menu", aProperty: "MenuText");
            var dupLoca = BoundSlot(store, 0x0100000000000947, "el", "Dup loca");

            var folder = Temp("ss_prop_in");
            WriteFile(folder, "act1/single.mp3", "audio-single");
            WriteFile(folder, "multi.mp3", "audio-multi");
            WriteFile(folder, "dup1.mp3", "audio-dup1");
            WriteFile(folder, "dup2.mp3", "audio-dup2");

            var doc = new SpreadsheetDocument
            {
                Entries = new List<SpreadsheetEntry>
                {
                    // Bare LocaId on single-VO fragment + explicit relative subfolder path
                    new SpreadsheetEntry { RowNumber = 2, RawLocaId = "0x0100000000000945", FragmentId = 0x0100000000000945, AudioFilename = "act1/single.mp3" },
                    // Bare LocaId on multi-VO fragment -> ambiguous Conflict
                    new SpreadsheetEntry { RowNumber = 3, RawLocaId = "0x0100000000000946", FragmentId = 0x0100000000000946, AudioFilename = "multi.mp3" },
                    // Duplicate LocaId rows pointing to different files -> Conflict offering both
                    new SpreadsheetEntry { RowNumber = 4, RawLocaId = "0x0100000000000947.Text", FragmentId = 0x0100000000000947, LocaIdProperty = "Text", AudioFilename = "dup1.mp3" },
                    new SpreadsheetEntry { RowNumber = 5, RawLocaId = "0x0100000000000947.Text", FragmentId = 0x0100000000000947, LocaIdProperty = "Text", AudioFilename = "dup2.mp3" },
                },
            };

            var plan = VoiceOverTransferCore.PlanSpreadsheetImport(
                new[] { singleProp, multiProp1, multiProp2, dupLoca },
                doc, "el", folder, Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories), SameContent);

            Equal(TransferStatus.Ready, plan.Rows.Single(r => r.SpreadsheetSlot?.FragmentId == 0x0100000000000945).Status, "bare LocaId with relative subfolder matches single-VO fragment");
            Check(plan.Rows.Any(r => r.Status == TransferStatus.Conflict && r.Title.Contains("0x0100000000000946")), "bare LocaId on multi-VO fragment is conflict");
            var dupRow = plan.Rows.Single(r => r.SpreadsheetSlot?.FragmentId == 0x0100000000000947);
            Equal(TransferStatus.Conflict, dupRow.Status, "duplicate LocaId with differing files is conflict");
            Equal(3, dupRow.Choices.Count, "duplicate LocaId offers skip plus both files");
        }

        private static void SharedAssetSameVsDifferentFiles()
        {
            var store = new Store(Temp("ss_shared_src"));
            var sharedRec = store.Add("0x0100000000000950_el", "el", aFragment: 0x0100000000000950);
            var recCopy = new VoRecord
            {
                AssetId = sharedRec.AssetId,
                FragmentId = 0x0100000000000951,
                Culture = "el",
                SourcePath = sharedRec.SourcePath,
                Speaker = sharedRec.Speaker,
                FragmentPath = "Flow / Branch B",
            };
            var slots = new[]
            {
                new SpreadsheetSlot { FragmentId = 0x0100000000000950, Property = "Text", Culture = "el", FragmentPath = "Flow / Branch A", BoundRecord = sharedRec },
                new SpreadsheetSlot { FragmentId = 0x0100000000000951, Property = "Text", Culture = "el", FragmentPath = "Flow / Branch B", BoundRecord = recCopy },
            };

            var folder = Temp("ss_shared_in");
            WriteFile(folder, "one.mp3", "audio-one");
            WriteFile(folder, "two.mp3", "audio-two");

            // Same file for both -> collapses to 1 Ready row with shared note
            var docSame = new SpreadsheetDocument
            {
                Entries = new List<SpreadsheetEntry>
                {
                    new SpreadsheetEntry { RowNumber = 2, RawLocaId = "0x0100000000000950.Text", FragmentId = 0x0100000000000950, LocaIdProperty = "Text", AudioFilename = "one.mp3" },
                    new SpreadsheetEntry { RowNumber = 3, RawLocaId = "0x0100000000000951.Text", FragmentId = 0x0100000000000951, LocaIdProperty = "Text", AudioFilename = "one.mp3" },
                },
            };
            var planSame = VoiceOverTransferCore.PlanSpreadsheetImport(slots, docSame, "el", folder, Directory.EnumerateFiles(folder), SameContent);
            var readyRows = planSame.Rows.Where(r => r.Status == TransferStatus.Ready).ToList();
            Equal(1, readyRows.Count, "shared asset with same file collapses to 1 replace row");
            Check(readyRows[0].Detail.Contains("shared by 2 fragments"), "shared asset flagged");

            // Different files for the two fragments sharing one asset -> Conflict on both
            var docDiff = new SpreadsheetDocument
            {
                Entries = new List<SpreadsheetEntry>
                {
                    new SpreadsheetEntry { RowNumber = 2, RawLocaId = "0x0100000000000950.Text", FragmentId = 0x0100000000000950, LocaIdProperty = "Text", AudioFilename = "one.mp3" },
                    new SpreadsheetEntry { RowNumber = 3, RawLocaId = "0x0100000000000951.Text", FragmentId = 0x0100000000000951, LocaIdProperty = "Text", AudioFilename = "two.mp3" },
                },
            };
            var planDiff = VoiceOverTransferCore.PlanSpreadsheetImport(slots, docDiff, "el", folder, Directory.EnumerateFiles(folder), SameContent);
            Equal(2, planDiff.Rows.Count(r => r.Status == TransferStatus.Conflict), "shared asset with conflicting files flags both rows");
            Equal(0, VoiceOverTransferCore.RowsToApply(planDiff.Rows).Count(), "shared conflict applies nothing automatically");
        }

        private static void MixedScaleScenario()
        {
            var store = new Store(Temp("ss_scale_src"));
            var folder = Temp("ss_scale_in");
            var slots = new List<SpreadsheetSlot>();
            var xlsxRows = new List<string[]>
            {
                new[] { "Property", "Speaker", "Spoken Text\nGreek (el)", "Audio Filename (New)", "LocaId" },
            };

            // 20 true unchanged (same bytes + same base name), 30 same audio with different name,
            // 30 changed bound (2 with typos, 3 with drift), 40 unbound new (1 with typo, 2 with drift), 2 deleted
            ulong nextId = 0x0100000000001000;
            for (int i = 0; i < 20; i++, nextId++)
            {
                var text = $"Unchanged line {i}";
                var slot = BoundSlot(store, nextId, "el", text);
                slots.Add(slot);
                var fn = $"{VoiceOverTransferCore.FormatFragmentId(nextId)}_el.mp3";
                File.Copy(slot.BoundRecord.SourcePath, Path.Combine(folder, fn));
                xlsxRows.Add(new[] { "Text", "ActorA", text, fn, $"{VoiceOverTransferCore.FormatFragmentId(nextId)}.Text" });
            }

            for (int i = 0; i < 30; i++, nextId++)
            {
                var text = $"Same audio diff name {i}";
                var slot = BoundSlot(store, nextId, "el", text);
                slots.Add(slot);
                var fn = $"same_diffname_{i:D3}.mp3";
                File.Copy(slot.BoundRecord.SourcePath, Path.Combine(folder, fn));
                xlsxRows.Add(new[] { "Text", "ActorA", text, fn, $"{VoiceOverTransferCore.FormatFragmentId(nextId)}.Text" });
            }

            for (int i = 0; i < 30; i++, nextId++)
            {
                var articyText = i < 3 ? $"Edited line {i} in articy" : $"Changed line {i}";
                var sheetText = $"Changed line {i}";
                var slot = BoundSlot(store, nextId, "el", articyText);
                slots.Add(slot);
                var diskFn = $"changed_{i:D3}.mp3";
                var sheetFn = i < 2 ? $"changed_typo_{i:D3}.mp3" : diskFn;
                WriteFile(folder, diskFn, $"new-bound-audio-{i}");
                xlsxRows.Add(new[] { "Text", "ActorA", sheetText, sheetFn, $"{VoiceOverTransferCore.FormatFragmentId(nextId)}.Text" });
            }

            for (int i = 0; i < 40; i++, nextId++)
            {
                var articyText = i < 2 ? $"Rewritten new line {i}" : $"New line {i}";
                var sheetText = $"New line {i}";
                var slot = UnboundSlot(nextId, "el", articyText);
                slots.Add(slot);
                var diskFn = $"new_{i:D3}.mp3";
                var sheetFn = i == 0 ? "new_typo_000.mp3" : diskFn;
                WriteFile(folder, diskFn, $"brand-new-audio-{i}");
                xlsxRows.Add(new[] { "Text", "ActorB", sheetText, sheetFn, $"{VoiceOverTransferCore.FormatFragmentId(nextId)}.Text" });
            }

            for (int i = 0; i < 2; i++, nextId++)
            {
                var fn = $"deleted_{i}.mp3";
                WriteFile(folder, fn, $"deleted-audio-{i}");
                xlsxRows.Add(new[] { "Text", "ActorC", $"Cut line {i}", fn, $"{VoiceOverTransferCore.FormatFragmentId(nextId)}.Text" });
            }

            var xlsxPath = WriteXlsx(Path.Combine(Temp("ss_scale_sheet"), "voiceover.xlsx"), "Voiceover Export", xlsxRows);
            var doc = SpreadsheetReader.Read(xlsxPath);
            var plan = VoiceOverTransferCore.PlanSpreadsheetImport(slots, doc, "el", folder, Directory.EnumerateFiles(folder), SameContent);

            Equal(20, plan.Rows.Count(r => r.Status == TransferStatus.Unchanged), "scale: 20 true unchanged");
            Equal(30, plan.Rows.Count(r => r.Status == TransferStatus.SameContent), "scale: 30 same audio with different name");
            Equal(28, plan.Rows.Count(r => r.Status == TransferStatus.Ready && r.Action == TransferAction.Replace), "scale: 28 ready replace");
            Equal(39, plan.Rows.Count(r => r.Status == TransferStatus.Ready && r.Action == TransferAction.ImportNew), "scale: 39 ready new asset");
            Equal(2, plan.Rows.Count(r => r.Status == TransferStatus.Conflict && r.Action == TransferAction.Replace), "scale: 2 conflict replace");
            Equal(1, plan.Rows.Count(r => r.Status == TransferStatus.Conflict && r.Action == TransferAction.ImportNew), "scale: 1 conflict new");
            Equal(5, plan.ScriptDriftCount, "scale: 5 script-drift warnings");
            Equal(67, VoiceOverTransferCore.RowsToApply(plan.Rows).Count(), "scale: 67 auto-selected (28 replace + 39 new)");
        }
    }
}
