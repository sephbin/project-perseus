using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Autodesk.Revit.DB;
using Newtonsoft.Json;
using OfficeOpenXml;
using ProjectPerseus.config;
using ProjectPerseus.logging;
using ProjectPerseus.models;
using ProjectPerseus.revit;
using ProjectPerseus.util;
using ProjectPerseus.web;
using RevitElement = Autodesk.Revit.DB.Element;

namespace ProjectPerseus.sync
{
    public class KeyScheduleService
    {
        public const string KeyParamName = "Key Name";

        public List<KeyScheduleConfig> LoadConfig(Document doc)
        {
            return KeyScheduleStorage.Load(doc);
        }

        // Read all rows from a Revit key schedule (used by Export).
        public KeyScheduleData ReadFromRevit(Document doc, string scheduleName)
        {
            ViewSchedule vs = FindKeySchedule(doc, scheduleName);
            if (vs == null)
            {
                Log.Warn($"[KeyScheduleService] Key schedule '{scheduleName}' not found in document");
                return null;
            }

            List<ScheduleField> fields = GetVisibleFields(vs.Definition);
            TableSectionData section = vs.GetTableData().GetSectionData(SectionType.Body);
            int rowCount = section.NumberOfRows;
            int colCount = section.NumberOfColumns;

            var data = new KeyScheduleData { ScheduleName = scheduleName };
            data.ColumnNames = fields.Select(f => f.GetName()).ToList();

            for (int r = 1; r < rowCount; r++)
            {
                var row = new Dictionary<string, string>();
                for (int c = 0; c < Math.Min(colCount, fields.Count); c++)
                    row[fields[c].GetName()] = section.GetCellText(r, c);
                data.Rows.Add(row);
            }

            Log.Info($"[KeyScheduleService] Read {data.Rows.Count} rows from '{scheduleName}'");
            return data;
        }

        // Import all rows from excelData into the named schedule.
        // Creates new elements for keys not already present; updates existing elements.
        // Returns (created, updated) counts.
        public (int created, int updated) ImportRows(Document doc, KeyScheduleData excelData, string scheduleName)
        {
            ViewSchedule vs = FindKeySchedule(doc, scheduleName);
            if (vs == null)
            {
                Log.Warn($"[KeyScheduleService] ImportRows: '{scheduleName}' not found");
                return (0, 0);
            }

            int created = 0, updated = 0, unchanged = 0, existingRows = 0;
            var clock = System.Diagnostics.Stopwatch.StartNew();

            using (Transaction t = new Transaction(doc, $"Perseus: Import {scheduleName}"))
            {
                t.Start();

                EnsureScheduleFields(vs, excelData.ColumnNames);

                // The schedule's rows, read ONCE. This used to run two collectors over the schedule for every Excel
                // row (one to find the key, two around each InsertRow): ~1 s per new row, so a first import of 581
                // rows held Revit's sync for 8 minutes (NST, 2026-12-15).
                var known = new HashSet<ElementId>();
                var byKey = new Dictionary<string, RevitElement>(StringComparer.OrdinalIgnoreCase);
                foreach (RevitElement e in new FilteredElementCollector(doc, vs.Id).WhereElementIsNotElementType().ToElements())
                {
                    known.Add(e.Id);
                    string k = e.LookupParameter(KeyParamName)?.AsString();
                    if (!string.IsNullOrEmpty(k) && !byKey.ContainsKey(k)) byKey[k] = e;
                }
                existingRows = known.Count;

                // Rows whose key isn't in the schedule yet; a key repeated in Excel is created once, then updated.
                var toCreate = new List<(string Key, Dictionary<string, string> Row)>();
                var repeats = new List<(string Key, Dictionary<string, string> Row)>();
                var pendingKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var unchangedKeys = new List<string>();
                var excelKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                // Every row is logged as ADDED / EDITED (each changed field, old -> new) / UNCHANGED, and rows in the
                // schedule but not in Excel as EXTRA, so the log tells an addition from an edit from a missing row.
                foreach (var row in excelData.Rows)
                {
                    if (!row.TryGetValue(KeyParamName, out string keyName) || string.IsNullOrEmpty(keyName))
                    {
                        Log.Warn($"[KeyScheduleService]   Row has no '{KeyParamName}' — skipped");
                        continue;
                    }
                    excelKeys.Add(keyName);

                    if (byKey.TryGetValue(keyName, out RevitElement existing))
                    {
                        // Only values that differ are written: rewriting every row on every import edited (and checked
                        // out) all of the schedule's elements each time.
                        var changes = new List<string>();
                        if (SetElementParams(existing, row, changes))
                        {
                            Log.Info($"[KeyScheduleService]   EDITED '{keyName}' (id={existing.Id}): {string.Join("; ", changes)}");
                            updated++;
                        }
                        else { unchanged++; unchangedKeys.Add(keyName); }
                    }
                    else if (pendingKeys.Add(keyName)) toCreate.Add((keyName, row));
                    else repeats.Add((keyName, row));
                }

                var extraKeys = byKey.Keys.Where(k => !excelKeys.Contains(k)).OrderBy(k => k, StringComparer.OrdinalIgnoreCase).ToList();
                int blankRows = known.Count - byKey.Count;

                if (toCreate.Count > 0)
                {
                    if (existingRows == 0)
                        Log.Warn($"[KeyScheduleService] '{scheduleName}' in '{doc.Title}' has no rows: creating all {toCreate.Count} from Excel. " +
                                 "If it had rows before, they were deleted, or this is a different schedule of that name; " +
                                 "elements that used the old keys do not point at the new rows.");
                    created = CreateRows(doc, vs, known, toCreate, byKey);
                }

                foreach (var (key, row) in repeats)
                {
                    var changes = new List<string>();
                    if (byKey.TryGetValue(key, out RevitElement el) && SetElementParams(el, row, changes))
                    {
                        Log.Info($"[KeyScheduleService]   EDITED '{key}' (id={el.Id}, key repeated in Excel, later row wins): {string.Join("; ", changes)}");
                        updated++;
                    }
                    else Log.Info($"[KeyScheduleService]   DUPLICATE '{key}' in Excel (same values, ignored)");
                }

                if (unchangedKeys.Count > 0)
                    Log.Info($"[KeyScheduleService]   UNCHANGED ({unchangedKeys.Count}): {string.Join(", ", unchangedKeys)}");
                if (extraKeys.Count > 0)
                    Log.Info($"[KeyScheduleService]   EXTRA, in Revit not in Excel ({extraKeys.Count}, kept): {string.Join(", ", extraKeys)}");
                if (blankRows > 0)
                    Log.Info($"[KeyScheduleService]   {blankRows} row(s) with no '{KeyParamName}' in the schedule");

                t.Commit();
            }

            Log.Info($"[KeyScheduleService] '{scheduleName}' in '{doc.Title}': {created} added, {updated} edited, {unchanged} unchanged " +
                     $"(schedule had {existingRows} row(s) before) in {clock.ElapsedMilliseconds} ms");
            return (created, updated);
        }

        // Adds key rows for the given keys. All rows are inserted first, then ONE collector finds the new elements
        // (ElementIds are handed out in insertion order). If the count doesn't add up, the batch is rolled back and the
        // rows are added one at a time (one collector each), so a key is never written to the wrong row.
        private static int CreateRows(Document doc, ViewSchedule vs, HashSet<ElementId> known,
                                      List<(string Key, Dictionary<string, string> Row)> rows,
                                      Dictionary<string, RevitElement> byKey)
        {
            TableData tableData = vs.GetTableData();
            List<ElementId> newIds = null;

            using (var sub = new SubTransaction(doc))
            {
                sub.Start();
                try
                {
                    TableSectionData section = tableData.GetSectionData(SectionType.Body);
                    for (int i = 0; i < rows.Count; i++)
                    {
                        section.InsertRow(section.NumberOfRows);
                        section = tableData.GetSectionData(SectionType.Body);
                    }
                    newIds = NewRowIds(doc, vs, known);
                }
                catch (Exception ex)
                {
                    Log.Warn($"[KeyScheduleService] batch row insert failed ({ex.Message}); adding rows one at a time");
                    newIds = null;
                }

                if (newIds != null && newIds.Count == rows.Count) sub.Commit();
                else
                {
                    if (newIds != null)
                        Log.Warn($"[KeyScheduleService] batch insert of {rows.Count} row(s) produced {newIds.Count} element(s); adding rows one at a time");
                    sub.RollBack();
                    newIds = null;
                }
            }

            int created = 0;
            if (newIds != null)
            {
                for (int i = 0; i < rows.Count; i++)
                {
                    RevitElement el = doc.GetElement(newIds[i]);
                    known.Add(newIds[i]);
                    SetElementParams(el, rows[i].Row);
                    byKey[rows[i].Key] = el;
                    Log.Info($"[KeyScheduleService]   ADDED '{rows[i].Key}' (id={newIds[i]})");
                    created++;
                }
                return created;
            }

            foreach (var (key, row) in rows)
            {
                try
                {
                    TableSectionData section = tableData.GetSectionData(SectionType.Body);
                    section.InsertRow(section.NumberOfRows);
                    List<ElementId> added = NewRowIds(doc, vs, known);
                    if (added.Count == 0)
                    {
                        Log.Warn($"[KeyScheduleService]   ADD '{key}' failed: element not found after InsertRow");
                        continue;
                    }
                    foreach (var id in added) known.Add(id);
                    RevitElement el = doc.GetElement(added[0]);
                    SetElementParams(el, row);
                    byKey[key] = el;
                    Log.Info($"[KeyScheduleService]   ADDED '{key}' (id={added[0]})");
                    created++;
                }
                catch (Exception ex)
                {
                    Log.Error($"[KeyScheduleService]   ADD '{key}' failed: {ex.Message}");
                    Log.Exception(ex);
                }
            }
            return created;
        }

        private static List<ElementId> NewRowIds(Document doc, ViewSchedule vs, HashSet<ElementId> known)
        {
            return new FilteredElementCollector(doc, vs.Id)
                .WhereElementIsNotElementType()
                .ToElementIds()
                .Where(id => !known.Contains(id))
                .OrderBy(id => id.GetIdValue())
                .ToList();
        }

        // Returns all elements currently in the named schedule with their key name values.
        // Logs each element found (for post-import state verification).
        public List<(string keyName, RevitElement element)> GetScheduleElements(Document doc, string scheduleName)
        {
            ViewSchedule vs = FindKeySchedule(doc, scheduleName);
            if (vs == null)
            {
                Log.Warn($"[KeyScheduleService] GetScheduleElements: '{scheduleName}' not found");
                return new List<(string, RevitElement)>();
            }

            var result = new List<(string, RevitElement)>();

            foreach (RevitElement e in new FilteredElementCollector(doc, vs.Id)
                .WhereElementIsNotElementType()
                .ToElements())
            {
                string key = e.LookupParameter(KeyParamName)?.AsString() ?? "";
                Log.Info($"[KeyScheduleService]   Element id={e.Id} '{KeyParamName}'='{key}'");
                result.Add((key, e));
            }

            return result;
        }

        public KeyScheduleData ReadFromExcel(string filePath, string sheetName)
        {
            filePath = Environment.ExpandEnvironmentVariables(filePath);
            try
            {
                return ReadFromExcelEpPlus(filePath, sheetName);
            }
            catch (IOException ioEx)
            {
                // File is likely locked by a running Excel instance — try COM fallback
                Log.Warn($"[KeyScheduleService] EPPlus could not open '{filePath}' ({ioEx.Message}) — trying COM fallback");
                KeyScheduleData comResult = ReadFromExcelCom(filePath, sheetName);
                if (comResult != null) return comResult;
                throw; // COM also failed; surface the original IO error
            }
        }

        private static KeyScheduleData ReadFromExcelEpPlus(string filePath, string sheetName)
        {
            using (var package = new ExcelPackage(new FileInfo(filePath)))
            {
                ExcelWorksheet sheet = package.Workbook.Worksheets[sheetName];
                if (sheet == null)
                {
                    Log.Warn($"[KeyScheduleService] EPPlus: sheet '{sheetName}' not found in {filePath}");
                    return null;
                }

                int totalRows = sheet.Dimension?.Rows ?? 0;
                int totalCols = sheet.Dimension?.Columns ?? 0;
                if (totalRows < 1) return new KeyScheduleData { ScheduleName = sheetName };

                var data = new KeyScheduleData { ScheduleName = sheetName };
                for (int c = 1; c <= totalCols; c++)
                    data.ColumnNames.Add(sheet.Cells[1, c].Text ?? $"Col{c}");

                for (int r = 2; r <= totalRows; r++)
                {
                    var row = new Dictionary<string, string>();
                    for (int c = 1; c <= totalCols; c++)
                        row[data.ColumnNames[c - 1]] = sheet.Cells[r, c].Text ?? "";
                    data.Rows.Add(row);
                }

                Log.Info($"[KeyScheduleService] EPPlus: read {data.Rows.Count} rows from '{sheetName}'");
                return data;
            }
        }

        // Marshal.GetActiveObject was removed in .NET 5+; call the Win32 API directly.
        [DllImport("ole32.dll")]
        private static extern int CLSIDFromProgID(
            [MarshalAs(UnmanagedType.LPWStr)] string lpszProgID, out Guid pclsid);

        [DllImport("oleaut32.dll", PreserveSig = false)]
        private static extern void GetActiveObject(
            [In] ref Guid rclsid, IntPtr pvReserved,
            [MarshalAs(UnmanagedType.IUnknown)] out object ppunk);

        private static object GetActiveComObject(string progId)
        {
            if (CLSIDFromProgID(progId, out Guid clsid) != 0) return null;
            try { GetActiveObject(ref clsid, IntPtr.Zero, out object obj); return obj; }
            catch (COMException) { return null; }
        }

        // Reads from a workbook already open in Excel via COM late-binding.
        // Requires Excel to be running and the file to be open in it.
        // Does NOT close or modify the workbook.
        private static KeyScheduleData ReadFromExcelCom(string filePath, string sheetName)
        {
            object excelObj = GetActiveComObject("Excel.Application");
            if (excelObj == null)
            {
                Log.Warn("[KeyScheduleService] COM: Excel is not running — cannot use COM fallback");
                return null;
            }

            dynamic excel = excelObj;
            dynamic targetWb = null;
            dynamic targetWs = null;
            dynamic usedRange = null;

            try
            {
                // Find the workbook by full path
                foreach (dynamic wb in excel.Workbooks)
                {
                    try
                    {
                        if (string.Equals(wb.FullName?.ToString(), filePath,
                                          StringComparison.OrdinalIgnoreCase))
                        {
                            targetWb = wb;
                            break;
                        }
                    }
                    catch { }
                }

                if (targetWb == null)
                {
                    Log.Warn($"[KeyScheduleService] COM: '{Path.GetFileName(filePath)}' is not open in Excel");
                    return null;
                }

                // Find the worksheet
                foreach (dynamic ws in targetWb.Worksheets)
                {
                    try
                    {
                        if (string.Equals(ws.Name?.ToString(), sheetName,
                                          StringComparison.OrdinalIgnoreCase))
                        {
                            targetWs = ws;
                            break;
                        }
                    }
                    catch { }
                }

                if (targetWs == null)
                {
                    Log.Warn($"[KeyScheduleService] COM: sheet '{sheetName}' not found in open workbook");
                    return null;
                }

                usedRange = targetWs.UsedRange;
                int rows = (int)usedRange.Rows.Count;
                int cols = (int)usedRange.Columns.Count;

                var data = new KeyScheduleData { ScheduleName = sheetName };
                if (rows < 1) return data;

                for (int c = 1; c <= cols; c++)
                {
                    object val = usedRange.Cells[1, c].Value2;
                    data.ColumnNames.Add(val?.ToString() ?? $"Col{c}");
                }

                for (int r = 2; r <= rows; r++)
                {
                    var row = new Dictionary<string, string>();
                    for (int c = 1; c <= cols; c++)
                    {
                        object val = usedRange.Cells[r, c].Value2;
                        row[data.ColumnNames[c - 1]] = val?.ToString() ?? "";
                    }
                    data.Rows.Add(row);
                }

                Log.Info($"[KeyScheduleService] COM: read {data.Rows.Count} rows from '{sheetName}'");
                return data;
            }
            catch (Exception ex)
            {
                Log.Warn($"[KeyScheduleService] COM: read failed: {ex.Message}");
                return null;
            }
            finally
            {
                if (usedRange  != null) try { Marshal.ReleaseComObject(usedRange);  } catch { }
                if (targetWs   != null) try { Marshal.ReleaseComObject(targetWs);   } catch { }
                if (targetWb   != null) try { Marshal.ReleaseComObject(targetWb);   } catch { }
                if (excelObj   != null) try { Marshal.ReleaseComObject(excelObj);   } catch { }
            }
        }

        public void WriteToExcel(KeyScheduleData data, string filePath, string sheetName)
        {
            filePath = Environment.ExpandEnvironmentVariables(filePath);
            string dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            FileInfo fileInfo = new FileInfo(filePath);
            using (var package = fileInfo.Exists ? new ExcelPackage(fileInfo) : new ExcelPackage())
            {
                ExcelWorksheet existing = package.Workbook.Worksheets[sheetName];
                if (existing != null)
                    package.Workbook.Worksheets.Delete(existing);

                ExcelWorksheet sheet = package.Workbook.Worksheets.Add(sheetName);

                for (int c = 0; c < data.ColumnNames.Count; c++)
                {
                    sheet.Cells[1, c + 1].Value = data.ColumnNames[c];
                    sheet.Cells[1, c + 1].Style.Font.Bold = true;
                }

                for (int r = 0; r < data.Rows.Count; r++)
                {
                    var row = data.Rows[r];
                    for (int c = 0; c < data.ColumnNames.Count; c++)
                    {
                        string col = data.ColumnNames[c];
                        sheet.Cells[r + 2, c + 1].Value = row.TryGetValue(col, out string val) ? val : "";
                    }
                }

                if (sheet.Dimension != null)
                    sheet.Cells[sheet.Dimension.Address].AutoFitColumns();

                package.SaveAs(fileInfo);
            }

            Log.Info($"[KeyScheduleService] Wrote {data.Rows.Count} rows → '{filePath}' [{sheetName}]");
        }

        public void PushToDjango(KeyScheduleData data, string endpoint)
        {
            try
            {
                string json = JsonConvert.SerializeObject(data, Formatting.None);
                string token = Config.Instance.ApiToken ?? "";
                string response = WebHelper.Post(endpoint, token, json);
                int preview = Math.Min(200, response?.Length ?? 0);
                Log.Info($"[KeyScheduleService] Django push '{endpoint}': {response?.Substring(0, preview)}");
            }
            catch (Exception ex)
            {
                Log.Error($"[KeyScheduleService] Django push failed for '{endpoint}': {ex.Message}");
                Log.Exception(ex);
            }
        }

        // Returns a new KeyScheduleData containing only rows that pass the cascading filter rules.
        // Rules apply in order; each matching rule whose Python expression returns truthy sets that
        // row's state (Include/Exclude), so later rules override earlier ones.
        // Empty/null filters returns data unchanged.
        public static KeyScheduleData ApplyFilters(KeyScheduleData data, List<KeyScheduleFilter> filters)
        {
            if (data == null || filters == null || filters.Count == 0) return data;

            var result = new KeyScheduleData { ScheduleName = data.ScheduleName };
            result.ColumnNames.AddRange(data.ColumnNames);

            int excluded = 0;
            foreach (var row in data.Rows)
            {
                bool included = true;
                foreach (var filter in filters)
                {
                    if (!string.IsNullOrWhiteSpace(filter.Expression) &&
                        FilterEvaluator.Evaluate(filter.Expression, row))
                    {
                        included = (filter.Action == FilterAction.Include);
                    }
                }
                if (included) result.Rows.Add(row);
                else excluded++;
            }

            if (excluded > 0)
                Log.Info($"[KeyScheduleService] ApplyFilters: {excluded}/{data.Rows.Count} row(s) filtered out of '{data.ScheduleName}'");
            return result;
        }

        // --- Private helpers ---

        // Adds any Excel column header that matches a schedulable field not yet visible in the schedule.
        // On duplicate names, the field with the lowest ParameterId wins.
        private static void EnsureScheduleFields(ViewSchedule vs, List<string> columnNames)
        {
            ScheduleDefinition def = vs.Definition;

            // Build name → best SchedulableField (lowest ParameterId on ties)
            var schedulable = new Dictionary<string, SchedulableField>(StringComparer.OrdinalIgnoreCase);
            foreach (SchedulableField sf in def.GetSchedulableFields())
            {
                string name = sf.GetName(vs.Document);
                if (!schedulable.TryGetValue(name, out SchedulableField existing) ||
                    sf.ParameterId.GetIdValue() < existing.ParameterId.GetIdValue())
                {
                    schedulable[name] = sf;
                }
            }

            // Collect names already visible in the schedule
            var visible = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < def.GetFieldCount(); i++)
                visible.Add(def.GetField(i).GetName());

            // Add any Excel column that is schedulable but not yet visible
            foreach (string col in columnNames)
            {
                if (visible.Contains(col)) continue;
                if (!schedulable.TryGetValue(col, out SchedulableField sf)) continue;

                try
                {
                    def.AddField(sf);
                    Log.Info($"[KeyScheduleService] Added field '{col}' to schedule '{vs.Name}'");
                }
                catch (Exception ex)
                {
                    Log.Warn($"[KeyScheduleService] Could not add field '{col}' to '{vs.Name}': {ex.Message}");
                }
            }
        }

        private static ViewSchedule FindKeySchedule(Document doc, string name)
        {
            return new FilteredElementCollector(doc)
                .OfClass(typeof(ViewSchedule))
                .Cast<ViewSchedule>()
                .FirstOrDefault(v => string.Equals(v.Name, name, StringComparison.OrdinalIgnoreCase));
        }

        private static List<ScheduleField> GetVisibleFields(ScheduleDefinition sdef)
        {
            var fields = new List<ScheduleField>();
            for (int i = 0; i < sdef.GetFieldCount(); i++)
            {
                ScheduleField f = sdef.GetField(i);
                if (!f.IsHidden) fields.Add(f);
            }
            return fields;
        }

        // Sets parameters on an element using column headers from the Excel row as parameter names.
        // Only values that differ are written. True = something changed; changes (optional) gets "Field: 'old' -> 'new'".
        private static bool SetElementParams(RevitElement element, Dictionary<string, string> row, List<string> changes = null)
        {
            bool changed = false;
            foreach (var kvp in row)
            {
                Parameter param = element.LookupParameter(kvp.Key);
                if (param == null || param.IsReadOnly) continue;
                string before = Display(param);
                if (TrySetParameter(param, kvp.Value))
                {
                    changed = true;
                    changes?.Add($"{kvp.Key}: '{before}' -> '{kvp.Value}'");
                }
            }
            return changed;
        }

        private static string Display(Parameter param)
        {
            try
            {
                if (!param.HasValue) return "";
                return param.StorageType == Autodesk.Revit.DB.StorageType.String
                    ? param.AsString() ?? ""
                    : param.AsValueString() ?? "";
            }
            catch { return "?"; }
        }

        private static bool TrySetParameter(Parameter param, string value)
        {
            try
            {
                switch (param.StorageType)
                {
                    case Autodesk.Revit.DB.StorageType.String:
                        if (string.Equals(param.AsString() ?? "", value ?? "", StringComparison.Ordinal)) return false;
                        return param.Set(value);
                    case Autodesk.Revit.DB.StorageType.Integer:
                        if (!int.TryParse(value, out int i) || (param.HasValue && param.AsInteger() == i)) return false;
                        return param.Set(i);
                    case Autodesk.Revit.DB.StorageType.Double:
                        if (!double.TryParse(value, out double d) || (param.HasValue && Math.Abs(param.AsDouble() - d) < 1e-9)) return false;
                        return param.Set(d);
                }
            }
            catch (Exception ex)
            {
                Log.Info($"[KeyScheduleService] Cannot set '{param.Definition.Name}' = '{value}': {ex.Message}");
            }
            return false;
        }
    }
}
