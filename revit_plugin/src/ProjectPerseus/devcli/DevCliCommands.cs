using System;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.UI;
using Newtonsoft.Json.Linq;
using ProjectPerseus.revit;

namespace ProjectPerseus.devcli
{
    /// <summary>
    /// Commands of the developer CLI (<see cref="DevCliServer"/>), run on Revit's main thread in an ExternalEvent.
    /// "doc" picks an open document by part of its title (default: the active one). All of them go through the normal
    /// Revit API, so Perseus' own event handlers (pre-sync, upload, SyncTrace...) run exactly as for a user.
    ///   ping | docs | version [doc]
    ///   newlocal central=&lt;path&gt; local=&lt;path&gt; [reuse=true]   create a local from a central and open + activate it
    ///   open path=&lt;path&gt;                                         open + activate (a local or any model)
    ///   close doc=..                                                close a document that is NOT the active one
    ///   move doc=.. [count=2] [category=Walls] [mm=10] [skip=0]     move elements of a category (own edits)
    ///   save | sync [comment=] [relinquish=true] | reload            on doc
    ///   diff doc=.. from=&lt;version guid&gt;                         Document.GetChangedElements(from)
    /// </summary>
    internal static class DevCliCommands
    {
        internal static JToken Run(UIApplication uiapp, string cmd, JObject a)
        {
            var app = uiapp.Application;
            switch ((cmd ?? "").ToLowerInvariant())
            {
                case "ping":
                    return new JObject
                    {
                        ["pid"] = System.Diagnostics.Process.GetCurrentProcess().Id,
                        ["revit"] = app.VersionNumber + " " + app.SubVersionNumber,
                        ["perseus"] = web.PluginInfo.Version,
                    };
                case "docs":
                    return new JArray(app.Documents.Cast<Document>().Select(d => Info(uiapp, d)));
                case "version":
                    return Info(uiapp, Doc(uiapp, a));
                case "uploadversion":   // what an upload would be stamped with now (sync/UploadVersion)
                {
                    var doc = Doc(uiapp, a);
                    var o = Info(uiapp, doc);
                    o["uploadVersion"] = sync.UploadVersion.For(doc).ToString();
                    return o;
                }
                case "newlocal":
                {
                    string central = Req(a, "central"), local = Req(a, "local");
                    if (!((bool?)a["reuse"] ?? false))
                    {
                        if (File.Exists(local)) File.Delete(local);
                        WorksharingUtils.CreateNewLocal(ModelPathUtils.ConvertUserVisiblePathToModelPath(central),
                                                        ModelPathUtils.ConvertUserVisiblePathToModelPath(local));
                    }
                    return Info(uiapp, uiapp.OpenAndActivateDocument(local).Document);
                }
                case "open":
                    return Info(uiapp, uiapp.OpenAndActivateDocument(Req(a, "path")).Document);
                case "close":
                {
                    var doc = Doc(uiapp, a);
                    if (uiapp.ActiveUIDocument?.Document?.Equals(doc) == true)
                        throw new InvalidOperationException("Revit can't close the active document from the API: open or " +
                                                            "activate another one first.");
                    string title = doc.Title;
                    doc.Close(false);
                    return new JObject { ["closed"] = title };
                }
                case "move":
                {
                    var doc = Doc(uiapp, a);
                    int count = (int?)a["count"] ?? 2, skip = (int?)a["skip"] ?? 0;
                    double feet = ((double?)a["mm"] ?? 10) / 304.8;
                    var bic = (BuiltInCategory)Enum.Parse(typeof(BuiltInCategory), "OST_" + ((string)a["category"] ?? "Walls"));
                    var ids = new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType()
                        .ToElementIds().OrderBy(i => i.GetIdValue()).Skip(skip).Take(count).ToList();
                    var before = Info(uiapp, doc);
                    using (var t = new Transaction(doc, "Perseus dev CLI: move"))
                    {
                        t.Start();
                        foreach (var id in ids) ElementTransformUtils.MoveElement(doc, id, new XYZ(feet, 0, 0));
                        t.Commit();
                    }
                    return new JObject
                    {
                        ["moved"] = new JArray(ids.Select(i => i.GetIdValue())), ["before"] = before, ["after"] = Info(uiapp, doc),
                    };
                }
                case "save":
                {
                    var doc = Doc(uiapp, a);
                    doc.Save();
                    return Info(uiapp, doc);
                }
                case "sync":
                {
                    var doc = Doc(uiapp, a);
                    var before = Info(uiapp, doc);
                    var s = new SynchronizeWithCentralOptions { Comment = (string)a["comment"] ?? "Perseus dev CLI" };
                    s.SetRelinquishOptions(new RelinquishOptions((bool?)a["relinquish"] ?? true));
                    doc.SynchronizeWithCentral(new TransactWithCentralOptions(), s);
                    return new JObject { ["before"] = before, ["after"] = Info(uiapp, doc) };
                }
                case "reload":
                {
                    var doc = Doc(uiapp, a);
                    var before = Info(uiapp, doc);
                    doc.ReloadLatest(new ReloadLatestOptions());
                    return new JObject { ["before"] = before, ["after"] = Info(uiapp, doc) };
                }
                case "diff":
                {
                    var doc = Doc(uiapp, a);
                    var d = doc.GetChangedElements(Guid.Parse(Req(a, "from")));
                    JToken Ids(System.Collections.Generic.ICollection<ElementId> ids) =>
                        new JObject { ["count"] = ids.Count, ["ids"] = new JArray(ids.Take(200).Select(i => i.GetIdValue())) };
                    return new JObject
                    {
                        ["from"] = Req(a, "from"), ["now"] = Info(uiapp, doc),
                        ["created"] = Ids(d.GetCreatedElementIds()), ["modified"] = Ids(d.GetModifiedElementIds()),
                        ["deleted"] = d.AreDeletedElementIdsAvailable ? Ids(d.GetDeletedElementIds()) : (JToken)"not available",
                    };
                }
                default:
                    throw new ArgumentException($"unknown command '{cmd}' (ping, docs, version, newlocal, open, close, move, " +
                                                "save, sync, reload, diff)");
            }
        }

        private static string Req(JObject a, string key) =>
            (string)a[key] ?? throw new ArgumentException($"missing argument '{key}'");

        private static Document Doc(UIApplication uiapp, JObject a)
        {
            string part = (string)a["doc"];
            if (string.IsNullOrEmpty(part))
                return uiapp.ActiveUIDocument?.Document ?? throw new InvalidOperationException("no active document");
            var docs = uiapp.Application.Documents.Cast<Document>()
                .Where(d => d.Title.IndexOf(part, StringComparison.OrdinalIgnoreCase) >= 0).ToList();
            if (docs.Count == 1) return docs[0];
            throw new ArgumentException(docs.Count == 0 ? $"no open document matches '{part}'"
                                                        : $"'{part}' matches {docs.Count} documents");
        }

        private static JObject Info(UIApplication uiapp, Document d)
        {
            var o = new JObject
            {
                ["title"] = d.Title, ["path"] = d.PathName,
                ["active"] = uiapp.ActiveUIDocument?.Document?.Equals(d) == true,
                ["workshared"] = d.IsWorkshared, ["modified"] = d.IsModified,
            };
            try
            {
                var v = Document.GetDocumentVersion(d);
                o["version"] = v?.VersionGUID.ToString();
                o["saves"] = v?.NumberOfSaves;
            }
            catch (Exception ex) { o["version"] = "error: " + ex.Message; }
            return o;
        }
    }
}
