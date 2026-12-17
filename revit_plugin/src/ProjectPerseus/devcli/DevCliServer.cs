using System;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using Newtonsoft.Json.Linq;
using ProjectPerseus.logging;

namespace ProjectPerseus.devcli
{
    /// <summary>
    /// Developer command line into a running Revit (tests such as INCREMENTAL_SYNC_PLAN.md stage 0), client
    /// revit_plugin/tools/perseus_cli.py. OFF unless %AppData%\ProjectPerseus\devcli.enabled exists: Perseus is installed
    /// for many users and this is a remote control.
    /// Transport: named pipe "perseus-devcli-&lt;pid&gt;", one JSON line per request / response. Every request must carry the
    /// session token written to %AppData%\ProjectPerseus\devcli\&lt;pid&gt;.json (only this Windows user can read it), so
    /// another user or machine reaching the pipe can't drive Revit.
    /// Commands run on Revit's main thread via an ExternalEvent (a valid API context: documents can be opened, synced,
    /// closed), see <see cref="DevCliCommands"/>. Revit dialogs shown while a command runs are reported in the response
    /// and answered only when the request says how ("answer": {"&lt;dialog id&gt;": result}).
    /// </summary>
    internal static class DevCliServer
    {
        private class Request
        {
            public JObject Body;
            public JObject Response;
            public readonly JArray Dialogs = new JArray();
            public readonly ManualResetEventSlim Done = new ManualResetEventSlim(false);
        }

        private static ExternalEvent _event;
        private static Request _pending;            // set by the pipe thread, taken by the handler
        private static Request _current;            // running on the main thread (dialog capture)
        private static string _token, _infoPath;
        private static volatile bool _stopping;

        internal static string EnableFile =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ProjectPerseus", "devcli.enabled");

        internal static void Start(UIControlledApplication app)
        {
            if (!File.Exists(EnableFile)) return;
            int pid = System.Diagnostics.Process.GetCurrentProcess().Id;
            string pipe = "perseus-devcli-" + pid;
            _token = Guid.NewGuid().ToString("N");
            var dir = Path.Combine(Path.GetDirectoryName(EnableFile), "devcli");
            Directory.CreateDirectory(dir);
            _infoPath = Path.Combine(dir, pid + ".json");
            File.WriteAllText(_infoPath, new JObject
            {
                ["pipe"] = pipe, ["token"] = _token, ["pid"] = pid,
                ["revit"] = app.ControlledApplication.VersionNumber, ["started"] = DateTime.Now.ToString("o"),
            }.ToString());
            _event = ExternalEvent.Create(new Handler());
            app.DialogBoxShowing += OnDialog;
            var t = new Thread(() => Serve(pipe)) { IsBackground = true, Name = "Perseus dev CLI" };
            t.Start();
            Log.Warn($"[DevCli] ENABLED ({EnableFile} exists): pipe {pipe}. Delete that file to turn it off.");
        }

        internal static void Stop(UIControlledApplication app)
        {
            if (_event == null) return;
            _stopping = true;
            try { app.DialogBoxShowing -= OnDialog; } catch { }
            try { File.Delete(_infoPath); } catch { }
        }

        private static void Serve(string pipeName)
        {
            while (!_stopping)
            {
                try
                {
                    using (var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte))
                    {
                        pipe.WaitForConnection();
                        var reader = new StreamReader(pipe, new UTF8Encoding(false));
                        var writer = new StreamWriter(pipe, new UTF8Encoding(false)) { AutoFlush = true };
                        string line = reader.ReadLine();
                        if (string.IsNullOrWhiteSpace(line)) continue;   // connected and left (e.g. an existence probe)
                        writer.WriteLine(Handle(line).ToString(Newtonsoft.Json.Formatting.None));
                        try { pipe.WaitForPipeDrain(); } catch { }
                    }
                }
                catch (Exception ex)
                {
                    // Never let this thread die with an exception (it would take Revit down).
                    try { Log.Info($"[DevCli] pipe: {ex.Message}"); Thread.Sleep(500); } catch { }
                }
            }
        }

        private static JObject Handle(string line)
        {
            JObject body;
            try { body = JObject.Parse(line ?? ""); }
            catch (Exception ex) { return Error("bad JSON: " + ex.Message); }
            if ((string)body["token"] != _token) return Error("bad token");
            if (Interlocked.CompareExchange(ref _pending, null, null) != null || _current != null)
                return Error("busy: another command is running");
            var req = new Request { Body = body };
            _pending = req;
            Log.Info($"[DevCli] {(string)body["cmd"]} {body["args"]?.ToString(Newtonsoft.Json.Formatting.None)}");
            _event.Raise();
            int timeout = (int?)body["timeout"] ?? 900;
            if (!req.Done.Wait(TimeSpan.FromSeconds(timeout)))
            {
                // Still queued (Revit not idle, e.g. a modal dialog open) or still running.
                Interlocked.CompareExchange(ref _pending, null, req);
                return Error($"timed out after {timeout} s (Revit busy or a dialog open?)");
            }
            return req.Response;
        }

        private static JObject Error(string msg) => new JObject { ["ok"] = false, ["error"] = msg };

        private static void OnDialog(object sender, DialogBoxShowingEventArgs e)
        {
            var req = _current;
            if (req == null) return;
            try
            {
                var d = new JObject { ["id"] = e.DialogId };
                if (e is TaskDialogShowingEventArgs td) d["message"] = td.Message;
                if (e is MessageBoxShowingEventArgs mb) d["message"] = mb.Message;
                var answer = req.Body["answer"]?[e.DialogId ?? ""];
                if (answer != null)
                {
                    e.OverrideResult((int)answer);
                    d["answered"] = (int)answer;
                }
                req.Dialogs.Add(d);
            }
            catch (Exception ex)
            {
                Log.Info($"[DevCli] dialog: {ex.Message}");
            }
        }

        private class Handler : IExternalEventHandler
        {
            public string GetName() => "Perseus dev CLI";

            public void Execute(UIApplication app)
            {
                var req = Interlocked.Exchange(ref _pending, null);
                if (req == null) return;
                _current = req;
                try
                {
                    var result = DevCliCommands.Run(app, (string)req.Body["cmd"], req.Body["args"] as JObject ?? new JObject());
                    req.Response = new JObject { ["ok"] = true, ["result"] = result };
                }
                catch (Exception ex)
                {
                    req.Response = new JObject { ["ok"] = false, ["error"] = $"{ex.GetType().Name}: {ex.Message}" };
                }
                finally
                {
                    _current = null;
                    if (req.Dialogs.Count > 0) req.Response["dialogs"] = req.Dialogs;
                    req.Done.Set();
                }
            }
        }
    }
}
