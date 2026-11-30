using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Threading;

namespace Qural
{
    // Ход удаления живёт отдельно от окна: закрыли окно посреди удаления — откроют снова и увидят, где остановились.
    static class UninstFlow
    {
        static readonly object gate = new object();
        public static string Phase = "idle";        // idle | running | scanning | found | cleaning | done
        public static Uninst.Prog Prog;
        public static List<Uninst.Item> Items = new List<Uninst.Item>();
        public static Uninst.Result Result;
        public static string Error = "";
        static volatile bool stopWaiting;
        public static event Action Changed;
        static void Raise() { var h = Changed; if (h != null) try { h(); } catch (Exception) { } }

        public static bool Busy { get { return Phase == "running" || Phase == "scanning" || Phase == "cleaning"; } }

        public static string Begin(Uninst.Prog p)
        {
            lock (gate)
            {
                if (Busy) return "Уже идёт удаление «" + Prog.Name + "»";
                Phase = "running"; Prog = p; Items = new List<Uninst.Item>(); Result = null; Error = ""; stopWaiting = false;
            }
            new Thread(Run) { IsBackground = true, Name = "Qural uninstall" }.Start();
            Raise();
            return null;
        }

        public static void StopWaiting() { stopWaiting = true; }

        static void Run()
        {
            try
            {
                string err = Uninst.Start(Prog);
                if (err != null) { Error = err; Phase = "idle"; Raise(); return; }
                // деинсталляторы NSIS / Inno копируют себя во временную папку и сразу выходят — ждём, пока исчезнет запись
                var sw = Stopwatch.StartNew();
                while (Uninst.Installed(Prog) && !stopWaiting && sw.Elapsed.TotalMinutes < 30) Thread.Sleep(1000);
                if (Uninst.Installed(Prog))
                {
                    Error = "«" + Prog.Name + "» не удалена — удаление отменили или оно ещё идёт";
                    Phase = "idle"; Raise(); return;
                }
                Phase = "scanning"; Raise();
                Thread.Sleep(1500);   // деинсталлятор мог ещё дочищать свои файлы
                Items = Uninst.Scan(Prog);
                if (Items.Count == 0) { Result = new Uninst.Result(); Phase = "done"; }
                else Phase = "found";
            }
            catch (Exception e) { Error = "Ошибка: " + e.Message; Phase = "idle"; ErrorLog.Write("uninstall", e); }
            Raise();
        }

        /// Удалить выбранные остатки: реестр — сначала в .reg, потом всё насовсем; что не вышло — одним окном UAC.
        public static void Clean(List<int> picked)
        {
            List<Uninst.Item> sel;
            lock (gate)
            {
                if (Phase != "found") return;
                sel = picked.Where(i => i >= 0 && i < Items.Count).Distinct().Select(i => Items[i]).ToList();
                if (sel.Count == 0) return;
                Phase = "cleaning";
            }
            Raise();
            new Thread(() =>
            {
                try
                {
                    string backup = Uninst.Backup(sel, Prog.Name);
                    var r = Uninst.Delete(sel, Uninst.OtherLocations(Prog));
                    if (r.Retry.Count > 0)
                    {
                        var er = Uninst.Elevated(r.Retry);
                        r.Done += er.Done; r.Freed += er.Freed; r.Failed.AddRange(er.Failed);
                        r.Retry.Clear();
                    }
                    r.Backup = backup;
                    Result = r;
                }
                catch (Exception e) { Result = new Uninst.Result(); Result.Failed.Add(e.Message); ErrorLog.Write("cleanup", e); }
                Phase = "done"; Raise();
            }) { IsBackground = true, Name = "Qural cleanup" }.Start();
        }

        public static void Dismiss()
        {
            lock (gate) { if (Busy) return; Phase = "idle"; Prog = null; Items = new List<Uninst.Item>(); Result = null; Error = ""; }
            Raise();
        }
    }

    // Вкладка «Удаление программ»
    partial class MainWindow
    {
        bool uninstPage;
        List<Uninst.Prog> uninstList = new List<Uninst.Prog>();
        DateTime uninstListAt;
        readonly Dictionary<string, string> uninstIcons = new Dictionary<string, string>();

        void UninstWatch(bool on)
        {
            if (on == uninstPage) return;
            uninstPage = on;
            if (on) { UninstFlow.Changed += OnUninstFlow; SendUninstState(); if ((DateTime.UtcNow - uninstListAt).TotalSeconds > 20) LoadUninstList(); else SendUninstList(); }
            else UninstFlow.Changed -= OnUninstFlow;
        }

        void OnUninstFlow()
        {
            try { app.Invoke(() => { SendUninstState(); if (UninstFlow.Phase == "found" || UninstFlow.Phase == "done" || UninstFlow.Phase == "idle") LoadUninstList(); }); } catch (Exception) { }
        }

        void OnUninst(Dictionary<string, object> m)
        {
            string type = Str(m, "type");
            switch (type)
            {
                case "list": LoadUninstList(); break;
                case "remove":
                    {
                        var p = uninstList.FirstOrDefault(x => x.Id == Str(m, "id"));
                        string err = p == null ? "Программа не найдена — обновите список" : UninstFlow.Begin(p);
                        if (err != null) Toast("uninst", err, false);
                        break;
                    }
                case "stopWait": UninstFlow.StopWaiting(); break;
                case "clean":
                    {
                        var idx = new List<int>();
                        object o; if (m.TryGetValue("idx", out o)) { var arr = o as object[] ?? (o is System.Collections.ArrayList ? ((System.Collections.ArrayList)o).ToArray() : new object[0]); foreach (var v in arr) idx.Add(Convert.ToInt32(v)); }
                        UninstFlow.Clean(idx);
                        break;
                    }
                case "dismiss": UninstFlow.Dismiss(); break;
                case "openBackup":
                    {
                        var r = UninstFlow.Result;
                        if (r != null && r.Backup.Length > 0 && Directory.Exists(r.Backup)) try { Process.Start("explorer.exe", "\"" + r.Backup + "\""); } catch (Exception) { }
                        break;
                    }
            }
        }

        bool uninstLoading;
        void LoadUninstList()
        {
            if (uninstLoading) return;
            uninstLoading = true;
            if (ready) Post("uninst", new { type = "loading" });
            new Thread(() =>
            {
                List<Uninst.Prog> list;
                try { list = Uninst.List(); } catch (Exception e) { list = new List<Uninst.Prog>(); ErrorLog.Write("uninst list", e); }
                app.Invoke(() => { uninstList = list; uninstListAt = DateTime.UtcNow; uninstLoading = false; SendUninstList(); });
                // значки — следом, по одному разу
                var icons = new Dictionary<string, string>();
                foreach (var p in list)
                {
                    lock (uninstIcons) if (uninstIcons.ContainsKey(p.Id)) continue;
                    string ic = IconOf(p);
                    lock (uninstIcons) uninstIcons[p.Id] = ic;
                    if (ic.Length > 0) icons[p.Id] = ic;
                    if (icons.Count >= 25) { var batch = icons; icons = new Dictionary<string, string>(); app.Invoke(() => { if (ready && uninstPage) Post("uninst", new { type = "icons", icons = batch }); }); }
                }
                if (icons.Count > 0) app.Invoke(() => { if (ready && uninstPage) Post("uninst", new { type = "icons", icons = icons }); });
            }) { IsBackground = true, Name = "Qural uninstall list" }.Start();
        }

        void SendUninstList()
        {
            if (!ready || !uninstPage) return;
            Dictionary<string, string> known;
            lock (uninstIcons) known = new Dictionary<string, string>(uninstIcons);
            Post("uninst", new
            {
                type = "list",
                progs = uninstList.Select(p => new
                {
                    id = p.Id, name = p.Name, publisher = p.Publisher, version = p.Version, date = p.Date, bytes = p.Bytes, store = p.Store,
                    icon = known.ContainsKey(p.Id) ? known[p.Id] : ""
                }).ToArray()
            });
        }

        void SendUninstState()
        {
            if (!ready || !uninstPage) return;
            var p = UninstFlow.Prog; var r = UninstFlow.Result;
            Post("uninst", new
            {
                type = "state",
                phase = UninstFlow.Phase, error = UninstFlow.Error,
                prog = p == null ? null : new { id = p.Id, name = p.Name, store = p.Store },
                items = UninstFlow.Items.Select(i => new { kind = i.Kind, label = i.Label, bytes = i.Bytes, exact = i.Exact }).ToArray(),
                result = r == null ? null : new { done = r.Done, freed = r.Freed, failed = r.Failed.ToArray(), backup = r.Backup }
            });
        }

        // значок программы: из DisplayIcon (exe / ico) или логотип пакета Store (png, иногда с .scale-100 в имени)
        static string IconOf(Uninst.Prog p)
        {
            try
            {
                string path = Environment.ExpandEnvironmentVariables(p.IconPath ?? "");
                if (path.Length == 0) return "";
                if (p.Store)
                {
                    if (!File.Exists(path))
                    {
                        string dir = Path.GetDirectoryName(path), stem = Path.GetFileNameWithoutExtension(path);
                        if (!Directory.Exists(dir)) return "";
                        path = Directory.GetFiles(dir, stem + ".scale-*.png").OrderBy(f => f.Length).FirstOrDefault() ?? Directory.GetFiles(dir, stem + "*.png").FirstOrDefault();
                        if (path == null) return "";
                    }
                    if (new FileInfo(path).Length > 200 * 1024) return "";
                    return "data:image/png;base64," + Convert.ToBase64String(File.ReadAllBytes(path));
                }
                if (!File.Exists(path)) return "";
                using (var ico = Icon.ExtractAssociatedIcon(path))
                using (var bmp = ico.ToBitmap())
                using (var ms = new MemoryStream())
                {
                    bmp.Save(ms, ImageFormat.Png);
                    return "data:image/png;base64," + Convert.ToBase64String(ms.ToArray());
                }
            }
            catch (Exception) { return ""; }
        }
    }
}
