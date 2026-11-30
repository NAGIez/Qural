using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;
using Windows.Management.Deployment;

namespace Qural
{
    // «Удаление программ»: список установленного (как в «Приложениях» Windows и из Microsoft Store), запуск
    // собственного удаления программы, потом поиск остатков — папки, ярлыки, ключи реестра, автозапуск.
    // Остатки удаляются насовсем, только выбранные; ключи реестра перед этим сохраняются в .reg.
    // Защита: в списке остатков никогда не бывает корней (Program Files, AppData, профиль…), папок других
    // установленных программ, Windows, Qural и Claude; ссылки (junction) удаляются сами, внутрь не заходим.
    static class Uninst
    {
        public sealed class Prog
        {
            public string Id = "", Name = "", Publisher = "", Version = "", Date = "", Location = "", IconPath = "", Command = "";
            public string Hive = "", Key = "";            // где запись об удалении: HKLM64 / HKLM32 / HKCU и имя ключа
            public string FullName = "", Family = "";     // Microsoft Store
            public long Bytes;
            public bool Store;
        }

        public sealed class Item
        {
            public string Kind = "";      // dir | file | reg | run
            public string Path = "";      // dir/file — путь; reg — HKCU|Software\X; run — HKLM64|Software\…\Run|имя значения
            public string Label = "";     // как показать
            public long Bytes;
            public bool Exact;            // точное совпадение — отмечено сразу; похожее — не отмечено
        }

        const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
        const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

        // ───────────── список программ ─────────────

        public static List<Prog> List()
        {
            var list = new List<Prog>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var src in Sources())
            {
                try
                {
                    using (var root = RegistryKey.OpenBaseKey(src.Hive, src.View))
                    using (var un = root.OpenSubKey(UninstallKey))
                    {
                        if (un == null) continue;
                        foreach (string name in un.GetSubKeyNames())
                        {
                            try
                            {
                                using (var k = un.OpenSubKey(name))
                                {
                                    if (k == null) continue;
                                    var p = FromKey(k, name, src.Name);
                                    if (p == null) continue;
                                    if (!seen.Add(p.Name + "|" + p.Version)) continue;   // одна программа в двух видах реестра
                                    list.Add(p);
                                }
                            }
                            catch (Exception) { }
                        }
                    }
                }
                catch (Exception) { }
            }
            try { list.AddRange(StoreApps()); } catch (Exception) { }
            list.Sort((a, b) => string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase));
            return list;
        }

        sealed class Src { public string Name; public RegistryHive Hive; public RegistryView View; }
        static IEnumerable<Src> Sources()
        {
            yield return new Src { Name = "HKLM64", Hive = RegistryHive.LocalMachine, View = RegistryView.Registry64 };
            yield return new Src { Name = "HKLM32", Hive = RegistryHive.LocalMachine, View = RegistryView.Registry32 };
            yield return new Src { Name = "HKCU", Hive = RegistryHive.CurrentUser, View = RegistryView.Registry64 };
        }

        static RegistryKey Base(string hive)
        {
            if (hive == "HKCU") return RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64);
            return RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, hive == "HKLM32" ? RegistryView.Registry32 : RegistryView.Registry64);
        }

        static Prog FromKey(RegistryKey k, string keyName, string hive)
        {
            string name = S(k, "DisplayName");
            string cmd = S(k, "UninstallString");
            if (name.Length == 0 || cmd.Length == 0) return null;
            if (I(k, "SystemComponent") == 1) return null;
            if (S(k, "ParentKeyName").Length > 0) return null;                                   // обновления и дополнения
            string rt = S(k, "ReleaseType");
            if (rt.Length > 0 && Regex.IsMatch(rt, "update|hotfix|service pack", RegexOptions.IgnoreCase)) return null;
            if (Regex.IsMatch(keyName, @"^KB\d+$", RegexOptions.IgnoreCase)) return null;
            if (hive == "HKCU" && keyName == "Qural") return null;                                // себя не удаляем
            var p = new Prog
            {
                Id = hive + "|" + keyName, Name = name.Trim(), Publisher = S(k, "Publisher").Trim(), Version = S(k, "DisplayVersion").Trim(),
                Location = Unquote(S(k, "InstallLocation")).TrimEnd('\\'), Command = cmd, Hive = hive, Key = keyName
            };
            long kb = I(k, "EstimatedSize"); if (kb > 0) p.Bytes = kb * 1024;
            string d = S(k, "InstallDate");
            if (Regex.IsMatch(d, @"^\d{8}$")) p.Date = d.Substring(6, 2) + "." + d.Substring(4, 2) + "." + d.Substring(0, 4);
            string icon = Unquote(S(k, "DisplayIcon"));
            int comma = icon.LastIndexOf(','); if (comma > 2 && Regex.IsMatch(icon.Substring(comma + 1), @"^\s*-?\d+\s*$")) icon = icon.Substring(0, comma);
            p.IconPath = Unquote(icon);
            return p;
        }

        // приложения Microsoft Store текущего пользователя (без системных и библиотек)
        static IEnumerable<Prog> StoreApps()
        {
            var res = new List<Prog>();
            var pm = new PackageManager();
            foreach (var pkg in pm.FindPackagesForUser(""))
            {
                try
                {
                    if (pkg.IsFramework || pkg.IsResourcePackage) continue;
                    if (pkg.SignatureKind == Windows.ApplicationModel.PackageSignatureKind.System) continue;
                    string family = pkg.Id.FamilyName;
                    if (family.StartsWith("Claude_", StringComparison.OrdinalIgnoreCase)) continue;   // не трогаем Claude
                    string name = "";
                    try { name = pkg.DisplayName; } catch (Exception) { }
                    if (string.IsNullOrWhiteSpace(name) || name.StartsWith("ms-resource:")) continue;
                    string pub = "";
                    try { pub = pkg.PublisherDisplayName; } catch (Exception) { }
                    var v = pkg.Id.Version;
                    var p = new Prog
                    {
                        Id = "store|" + pkg.Id.FullName, Name = name, Publisher = pub ?? "", Version = v.Major + "." + v.Minor + "." + v.Build + "." + v.Revision,
                        Store = true, FullName = pkg.Id.FullName, Family = family
                    };
                    try { p.Date = pkg.InstalledDate.LocalDateTime.ToString("dd.MM.yyyy"); } catch (Exception) { }
                    try { p.IconPath = pkg.Logo != null ? pkg.Logo.LocalPath : ""; } catch (Exception) { }
                    try { p.Location = pkg.InstalledLocation.Path; } catch (Exception) { }
                    res.Add(p);
                }
                catch (Exception) { }
            }
            return res;
        }

        // ───────────── удаление самой программы ─────────────

        /// Запустить удаление: своё у программы (окно её деинсталлятора, может спросить UAC) или пакет Store.
        public static string Start(Prog p)
        {
            if (p.Store)
            {
                var op = new PackageManager().RemovePackageAsync(p.FullName);
                var info = (Windows.Foundation.IAsyncInfo)op;
                var sw = Stopwatch.StartNew();
                while (info.Status == Windows.Foundation.AsyncStatus.Started && sw.Elapsed.TotalMinutes < 5) Thread.Sleep(100);
                if (info.Status != Windows.Foundation.AsyncStatus.Completed) return "Windows не удалила приложение" + (info.ErrorCode != null ? ": " + info.ErrorCode.Message : "");
                return null;
            }
            string exe, args;
            var guid = Regex.Match(p.Command, @"\{[0-9A-Fa-f\-]{36}\}");
            if (p.Command.IndexOf("msiexec", StringComparison.OrdinalIgnoreCase) >= 0 && guid.Success) { exe = "msiexec.exe"; args = "/x" + guid.Value; }
            else Split(p.Command, out exe, out args);
            if (exe.Length == 0) return "Не понял команду удаления: " + p.Command;
            if (Path.IsPathRooted(exe) && !File.Exists(exe)) return "Нет программы удаления: " + exe;
            try { using (Process.Start(new ProcessStartInfo(exe, args) { UseShellExecute = true })) { } }
            catch (System.ComponentModel.Win32Exception e) { return e.NativeErrorCode == 1223 ? "Удаление отменено" : "Не запустилось удаление: " + e.Message; }
            return null;
        }

        /// Ещё установлена? (запись в «Приложениях» на месте; для Store — пакет на месте)
        public static bool Installed(Prog p)
        {
            if (p.Store)
            {
                try { return new PackageManager().FindPackageForUser("", p.FullName) != null; } catch (Exception) { return false; }
            }
            try
            {
                using (var b = Base(p.Hive)) using (var k = b.OpenSubKey(UninstallKey + "\\" + p.Key)) return k != null;
            }
            catch (Exception) { return true; }
        }

        // "C:\Program Files\X\unins000.exe" /SILENT  или  C:\Program Files\X\uninstall.exe --x (без кавычек, с пробелами)
        static void Split(string cmd, out string exe, out string args)
        {
            cmd = Environment.ExpandEnvironmentVariables(cmd.Trim());
            if (cmd.StartsWith("\""))
            {
                int q = cmd.IndexOf('"', 1);
                exe = q > 0 ? cmd.Substring(1, q - 1) : cmd.Trim('"');
                args = q > 0 ? cmd.Substring(q + 1).Trim() : "";
                return;
            }
            int e = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            if (e > 0) { exe = cmd.Substring(0, e + 4); args = cmd.Substring(e + 4).Trim(); return; }
            int sp = cmd.IndexOf(' ');
            exe = sp > 0 ? cmd.Substring(0, sp) : cmd; args = sp > 0 ? cmd.Substring(sp + 1) : "";
        }

        // ───────────── поиск остатков ─────────────

        public static List<Item> Scan(Prog p)
        {
            var items = new List<Item>();
            var others = OtherLocations(p);
            string n1 = CleanName(p.Name), n2 = WithoutPublisher(n1, p.Publisher);
            var pubs = PublisherNames(p.Publisher);
            // имя делят несколько программ («Python 3.12» → «Python» и рядом «Python Launcher», «Microsoft Edge» и
            // «Microsoft Edge WebView2») — совпадения по имени тогда только «похожие»: их проверяет сам человек
            bool shared = false;
            try
            {
                foreach (var o in List())
                {
                    if (o.Id == p.Id) continue;
                    string on = CleanName(o.Name);
                    if (Same(on, n1) || on.StartsWith(n1 + " ", StringComparison.OrdinalIgnoreCase) || (n2.Length > 0 && (Same(on, n2) || on.StartsWith(n2 + " ", StringComparison.OrdinalIgnoreCase)))) { shared = true; break; }
                }
            }
            catch (Exception) { }
            var dirs = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);   // путь → точное совпадение
            string loc = "";
            Action<string, bool> addDir = (path, exact) =>
            {
                if (string.IsNullOrEmpty(path)) return;
                if (shared && !path.Equals(loc, StringComparison.OrdinalIgnoreCase)) exact = false;
                try { path = Path.GetFullPath(path).TrimEnd('\\'); } catch (Exception) { return; }
                if (!Directory.Exists(path) || !SafeDir(path, others)) return;
                bool was; if (dirs.TryGetValue(path, out was)) { dirs[path] = was || exact; return; }
                dirs[path] = exact;
            };

            if (p.Store)
            {
                // Windows сама убирает данные пакета; остаётся иногда папка в Packages
                string pk = Path.Combine(Local, "Packages", p.Family);
                if (p.Family.Length > 0 && Directory.Exists(pk)) items.Add(DirItem(pk, true));
                return items;
            }

            // место установки — точно его
            loc = p.Location ?? "";
            addDir(p.Location, true);
            // папка значка — если её имя совпадает с программой
            foreach (string hint in new[] { DirOf(p.IconPath), DirOf(ExeOf(p.Command)) })
                if (hint != null && Matches(Path.GetFileName(hint), n1, n2)) addDir(hint, true);
            // Program Files, ProgramData, AppData: <Имя>, <Издатель>\<Имя>
            foreach (string root in Roots())
            {
                if (!Directory.Exists(root)) continue;
                foreach (string d in SafeDirs(root))
                {
                    string nm = Path.GetFileName(d);
                    if (Same(nm, n1)) addDir(d, true);
                    else if (n2.Length > 0 && Same(nm, n2)) addDir(d, false);
                    else if (pubs.Any(pb => Same(nm, pb)))
                        foreach (string e in SafeDirs(d))
                        {
                            string en = Path.GetFileName(e);
                            if (Same(en, n1) || (n2.Length > 0 && Same(en, n2))) addDir(e, true);
                        }
                }
            }
            // папки в «Пуске» с именем программы
            foreach (string sm in StartMenus())
                if (Directory.Exists(sm))
                    foreach (string d in SafeDirs(sm))
                        if (Same(Path.GetFileName(d), n1) || (n2.Length > 0 && Same(Path.GetFileName(d), n2))) addDir(d, true);

            // вложенные не нужны: удалится вместе с родителем
            var keep = dirs.Keys.Where(d => !dirs.Keys.Any(o => !o.Equals(d, StringComparison.OrdinalIgnoreCase) && d.StartsWith(o + "\\", StringComparison.OrdinalIgnoreCase))).ToList();
            foreach (string d in keep) items.Add(DirItem(d, dirs[d]));

            // ярлыки, которые ведут в найденные папки — только прошедшие проверку: место установки бывает общим
            // (Office, папка OBS с плагинами, Adobe) — по нему ярлыки других программ приняли бы за свои
            var targets = keep;
            Func<string, string> hitDir = t => t.Length == 0 ? null : targets.FirstOrDefault(d => t.StartsWith(d + "\\", StringComparison.OrdinalIgnoreCase));
            foreach (string folder in StartMenus().Concat(Desktops()))
            {
                if (!Directory.Exists(folder)) continue;
                IEnumerable<string> lnks;
                try { lnks = Directory.GetFiles(folder, "*.lnk", SearchOption.TopDirectoryOnly).Concat(SafeDirs(folder).SelectMany(d => SafeFiles(d, "*.lnk"))); }
                catch (Exception) { continue; }
                foreach (string l in lnks)
                {
                    if (keep.Any(d => l.StartsWith(d + "\\", StringComparison.OrdinalIgnoreCase))) continue;   // и так удалится с папкой
                    string t = LinkTarget(l);
                    string hd = hitDir(t);
                    if (hd != null || Same(Path.GetFileNameWithoutExtension(l), n1))
                        items.Add(new Item { Kind = "file", Path = l, Label = l, Bytes = Size(l), Exact = hd != null && dirs[hd] });
                }
            }

            // реестр: Software\<Имя>, Software\<Издатель>\<Имя>
            foreach (var rb in new[] { "HKCU|SOFTWARE", "HKLM64|SOFTWARE", "HKLM32|SOFTWARE" })
            {
                string hive = rb.Split('|')[0], sub = rb.Split('|')[1];
                try
                {
                    using (var b = Base(hive)) using (var sw = b.OpenSubKey(sub))
                    {
                        if (sw == null) continue;
                        foreach (string kn in sw.GetSubKeyNames())
                        {
                            if (RegDeny(kn)) continue;
                            if (Same(kn, n1)) items.Add(RegItem(hive, sub + "\\" + kn, !shared));
                            else if (n2.Length > 0 && Same(kn, n2)) items.Add(RegItem(hive, sub + "\\" + kn, false));
                            else if (pubs.Any(pb => Same(kn, pb)))
                                using (var pk = sw.OpenSubKey(kn))
                                    if (pk != null)
                                        foreach (string cn in pk.GetSubKeyNames())
                                            if (Same(cn, n1) || (n2.Length > 0 && Same(cn, n2))) items.Add(RegItem(hive, sub + "\\" + kn + "\\" + cn, !shared));
                        }
                    }
                }
                catch (Exception) { }
            }
            // автозапуск, который ведёт в найденные папки
            foreach (string hive in new[] { "HKCU", "HKLM64", "HKLM32" })
            {
                try
                {
                    using (var b = Base(hive)) using (var rk = b.OpenSubKey(RunKey))
                    {
                        if (rk == null) continue;
                        foreach (string vn in rk.GetValueNames())
                        {
                            string data = Convert.ToString(rk.GetValue(vn));
                            string rd = targets.FirstOrDefault(d => data.IndexOf(d + "\\", StringComparison.OrdinalIgnoreCase) >= 0);
                            if (rd != null)
                                items.Add(new Item { Kind = "run", Path = hive + "|" + RunKey + "|" + vn, Label = "Автозапуск: " + vn, Exact = dirs[rd] });
                        }
                    }
                }
                catch (Exception) { }
            }
            return items;
        }

        static Item DirItem(string d, bool exact) { return new Item { Kind = "dir", Path = d, Label = d, Bytes = Size(d), Exact = exact }; }
        static Item RegItem(string hive, string sub, bool exact)
        {
            return new Item { Kind = "reg", Path = hive + "|" + sub, Label = (hive == "HKCU" ? "HKCU\\" : "HKLM\\") + (hive == "HKLM32" ? sub.Replace("SOFTWARE\\", "SOFTWARE\\WOW6432Node\\") : sub), Exact = exact };
        }

        // ───────────── защита ─────────────

        static string Local { get { return Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData); } }
        static string Roaming { get { return Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData); } }

        static IEnumerable<string> Roots()
        {
            yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            yield return Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
            yield return Roaming;
            yield return Local;
            yield return Path.Combine(Local, "Programs");
            yield return Path.Combine(Path.GetDirectoryName(Local), "LocalLow");
        }
        static IEnumerable<string> StartMenus()
        {
            yield return Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms);
        }
        static IEnumerable<string> Desktops()
        {
            yield return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            yield return Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory);
        }

        // папки, которые нельзя удалять никогда (и всё, что их содержит)
        static HashSet<string> deny;
        static HashSet<string> Deny()
        {
            if (deny != null) return deny;
            var d = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Action<string> add = s => { if (!string.IsNullOrEmpty(s)) try { d.Add(Path.GetFullPath(s).TrimEnd('\\')); } catch (Exception) { } };
            foreach (Environment.SpecialFolder f in Enum.GetValues(typeof(Environment.SpecialFolder))) add(Environment.GetFolderPath(f));
            foreach (string r in Roots()) add(r);
            string pf = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), pf86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
            string pd = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), prof = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            foreach (string s in new[] {
                Path.Combine(pf, "Common Files"), Path.Combine(pf86, "Common Files"), Path.Combine(pf, "WindowsApps"), Path.Combine(pf, "Windows Defender"),
                Path.Combine(pd, "Microsoft"), Path.Combine(pd, "Packages"), Path.Combine(Local, "Microsoft"), Path.Combine(Roaming, "Microsoft"),
                Path.Combine(Local, "Packages"), Path.Combine(Local, "Temp"), Path.Combine(Local, "Programs", "Common"),
                Path.Combine(prof, "Downloads"), Path.Combine(prof, "OneDrive"), Path.Combine(prof, "AppData"),
                Path.GetTempPath(),
                // Qural, его сетевой модуль и Claude
                Path.Combine(Roaming, "Qural"), Path.Combine(Local, "Qural"), Path.Combine(Local, "Programs", "Qural"), Path.Combine(Local, "net-merge"),
                Application.StartupPath, Path.Combine(Roaming, "Claude"), Path.Combine(Local, "Packages", "Claude_pzs8sxrjxfjjc"),
                Path.Combine(Local, "AnthropicClaude"),
            }) add(s);
            foreach (var drive in DriveInfo.GetDrives()) add(drive.Name);
            return deny = d;
        }

        static readonly string Win = Environment.GetFolderPath(Environment.SpecialFolder.Windows).TrimEnd('\\');

        /// Можно ли удалить эту папку (или файл) — проверка для любого пути, и в помощнике с правами администратора тоже.
        public static bool SafeDir(string path, List<string> otherLocations)
        {
            string full;
            try { full = Path.GetFullPath(path).TrimEnd('\\'); } catch (Exception) { return false; }
            if (full.Split('\\').Length < 3) return false;                                       // C:\A — слишком близко к корню
            if (full.StartsWith(Win + "\\", StringComparison.OrdinalIgnoreCase) || full.Equals(Win, StringComparison.OrdinalIgnoreCase)) return false;
            foreach (string d in Deny())
                if (full.Equals(d, StringComparison.OrdinalIgnoreCase) || d.StartsWith(full + "\\", StringComparison.OrdinalIgnoreCase)) return false;
            foreach (string o in otherLocations)
                if (full.Equals(o, StringComparison.OrdinalIgnoreCase) || o.StartsWith(full + "\\", StringComparison.OrdinalIgnoreCase) || full.StartsWith(o + "\\", StringComparison.OrdinalIgnoreCase)) return false;
            return true;
        }

        static readonly string[] RegDenyNames = { "Microsoft", "Classes", "Policies", "Wow6432Node", "Clients", "RegisteredApplications", "Windows", "ODBC", "Intel", "Khronos", "Partner", "Setup", "Qural", "Anthropic" };
        static bool RegDeny(string keyName) { return RegDenyNames.Any(n => n.Equals(keyName, StringComparison.OrdinalIgnoreCase)); }

        /// Ключ реестра можно удалять: только HKCU\Software\X\… или HKLM\Software\X\…, не служебные.
        public static bool SafeKey(string hive, string sub)
        {
            if (hive != "HKCU" && hive != "HKLM64" && hive != "HKLM32") return false;
            var parts = sub.Split(new[] { '\\' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || !parts[0].Equals("SOFTWARE", StringComparison.OrdinalIgnoreCase)) return false;
            return !RegDeny(parts[1]);
        }

        /// Места установки остальных программ — их папки не трогаем.
        public static List<string> OtherLocations(Prog except)
        {
            var res = new List<string>();
            foreach (var p in List())
            {
                if (except != null && p.Id == except.Id) continue;
                if (p.Store) continue;
                foreach (string s in new[] { p.Location, DirOf(p.IconPath) })
                {
                    if (string.IsNullOrEmpty(s)) continue;
                    try
                    {
                        string f = Path.GetFullPath(s).TrimEnd('\\');
                        if (f.Split('\\').Length >= 3 && !Deny().Contains(f) && !f.StartsWith(Win, StringComparison.OrdinalIgnoreCase)) res.Add(f);
                    }
                    catch (Exception) { }
                }
            }
            return res;
        }

        // ───────────── удаление остатков ─────────────

        public sealed class Result { public int Done; public long Freed; public List<string> Failed = new List<string>(); public List<Item> Retry = new List<Item>(); public string Backup = ""; }

        /// Сохранить выбранные ключи реестра в .reg (в %APPDATA%\Qural\backups\<дата> <программа>).
        public static string Backup(List<Item> items, string progName)
        {
            var regs = items.Where(i => i.Kind == "reg" || i.Kind == "run").ToList();
            if (regs.Count == 0) return "";
            string safe = Regex.Replace(progName, @"[\\/:*?""<>|]", "_");
            string dir = Path.Combine(Store.Dir, "backups", DateTime.Now.ToString("yyyy-MM-dd HH-mm") + " " + safe);
            Directory.CreateDirectory(dir);
            int n = 0;
            foreach (var it in regs)
            {
                var a = it.Path.Split('|');
                string key = (a[0] == "HKCU" ? "HKCU\\" : "HKLM\\") + (a[0] == "HKLM32" ? a[1].Replace("SOFTWARE\\", "SOFTWARE\\WOW6432Node\\") : a[1]);
                string file = Path.Combine(dir, (++n) + ".reg");
                if (it.Kind == "run")
                {
                    // только это значение автозапуска, без остальных — копия не вернёт чужие значения в старом виде
                    try
                    {
                        string data;
                        using (var b = Base(a[0])) using (var k = b.OpenSubKey(a[1])) data = k == null ? null : Convert.ToString(k.GetValue(a[2]));
                        if (data == null) continue;
                        Func<string, string> q = x => "\"" + x.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
                        string full = (a[0] == "HKCU" ? "HKEY_CURRENT_USER\\" : "HKEY_LOCAL_MACHINE\\") + (a[0] == "HKLM32" ? a[1].Replace("SOFTWARE\\", "SOFTWARE\\WOW6432Node\\") : a[1]);
                        File.WriteAllText(file, "Windows Registry Editor Version 5.00\r\n\r\n[" + full + "]\r\n" + q(a[2]) + "=" + q(data) + "\r\n", Encoding.Unicode);
                    }
                    catch (Exception) { }
                    continue;
                }
                try
                {
                    using (var pr = Process.Start(new ProcessStartInfo("reg.exe", "export \"" + key + "\" \"" + file + "\" /y /reg:64") { CreateNoWindow = true, UseShellExecute = false }))
                        pr.WaitForExit(15000);
                }
                catch (Exception) { }
            }
            return dir;
        }

        /// Удалить насовсем. Каждый путь проверяется заново; что не вышло — в Failed (нужны права или занято).
        public static Result Delete(List<Item> items, List<string> others)
        {
            var r = new Result();
            foreach (var it in items)
            {
                try
                {
                    if (it.Kind == "dir" || it.Kind == "file")
                    {
                        if (!SafeDir(it.Path, others)) { r.Failed.Add(it.Path + " — защищённое место, пропущено"); continue; }
                        long size = Size(it.Path);
                        bool ok = it.Kind == "dir" ? DeleteDir(it.Path) : DeleteFile(it.Path);
                        if (ok) { r.Done++; r.Freed += size; } else r.Retry.Add(it);
                    }
                    else if (it.Kind == "reg")
                    {
                        var a = it.Path.Split('|');
                        if (!SafeKey(a[0], a[1])) { r.Failed.Add(it.Label + " — служебный ключ, пропущен"); continue; }
                        using (var b = Base(a[0])) b.DeleteSubKeyTree(a[1], false);
                        DeleteEmptyParent(a[0], a[1]);
                        r.Done++;
                    }
                    else if (it.Kind == "run")
                    {
                        var a = it.Path.Split('|');
                        if (!a[1].Equals(RunKey, StringComparison.OrdinalIgnoreCase)) { r.Failed.Add(it.Label + " — не автозапуск, пропущено"); continue; }
                        using (var b = Base(a[0])) using (var k = b.OpenSubKey(a[1], true)) if (k != null) k.DeleteValue(a[2], false);
                        r.Done++;
                    }
                }
                catch (Exception) { r.Retry.Add(it); }   // нет прав (HKLM, Program Files) или занято — попробуем с правами администратора
            }
            return r;
        }

        // ключ издателя остался пустым (после удаления программы) — убрать и его
        static void DeleteEmptyParent(string hive, string sub)
        {
            int cut = sub.LastIndexOf('\\');
            if (cut <= 0) return;
            string parent = sub.Substring(0, cut);
            if (!SafeKey(hive, parent)) return;
            try
            {
                using (var b = Base(hive))
                {
                    using (var k = b.OpenSubKey(parent))
                        if (k == null || k.SubKeyCount > 0 || k.ValueCount > 0) return;
                    b.DeleteSubKey(parent, false);
                }
            }
            catch (Exception) { }
        }

        // сами, без Directory.Delete(…, true): ссылку (junction / symlink) удаляем как ссылку, внутрь не заходим
        static bool DeleteDir(string dir)
        {
            try
            {
                var info = new DirectoryInfo(dir);
                if (!info.Exists) return true;
                if ((info.Attributes & FileAttributes.ReparsePoint) != 0) { info.Attributes = FileAttributes.Normal; Directory.Delete(dir, false); return true; }
                bool ok = true;
                foreach (var f in info.GetFiles()) ok &= DeleteFile(f.FullName);
                foreach (var d in info.GetDirectories()) ok &= DeleteDir(d.FullName);
                if (!ok) return false;
                info.Attributes = FileAttributes.Normal;
                Directory.Delete(dir, false);
                return true;
            }
            catch (Exception) { return false; }
        }

        static bool DeleteFile(string f)
        {
            try { if (!File.Exists(f)) return true; File.SetAttributes(f, FileAttributes.Normal); File.Delete(f); return true; }
            catch (Exception) { return false; }
        }

        // ───────────── помощник с правами администратора ─────────────

        /// Qural.exe --cleanup <файл задания>: удалить то, что без прав администратора не вышло (Program Files, HKLM).
        public static void RunElevatedJob(string jobFile)
        {
            var js = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
            Result r;
            try
            {
                var items = js.Deserialize<List<Item>>(File.ReadAllText(jobFile));
                r = Delete(items, OtherLocations(null));          // все пути проверяются заново — заданию не доверяем
                r.Failed.AddRange(r.Retry.Select(i => (i.Kind == "dir" || i.Kind == "file" ? i.Path : i.Label) + " — занято или нет доступа"));
                r.Retry.Clear();
            }
            catch (Exception e) { r = new Result(); r.Failed.Add("помощник: " + e.Message); }
            try { File.WriteAllText(jobFile + ".result", js.Serialize(r)); } catch (Exception) { }
        }

        /// Удалить то, что осталось, с правами администратора: одно окно UAC на всё.
        public static Result Elevated(List<Item> items)
        {
            var js = new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 };
            string job = Path.Combine(Path.GetTempPath(), "Qural-cleanup-" + Guid.NewGuid().ToString("N") + ".json");
            File.WriteAllText(job, js.Serialize(items));
            try
            {
                using (var p = Process.Start(new ProcessStartInfo(Application.ExecutablePath, "--cleanup \"" + job + "\"") { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden }))
                    p.WaitForExit(10 * 60 * 1000);
                return js.Deserialize<Result>(File.ReadAllText(job + ".result"));
            }
            catch (System.ComponentModel.Win32Exception) { var r = new Result(); r.Failed.AddRange(items.Select(i => i.Kind == "dir" || i.Kind == "file" ? i.Path : i.Label)); return r; }
            finally { try { File.Delete(job); File.Delete(job + ".result"); } catch (Exception) { } }
        }

        // ───────────── мелочи ─────────────

        static string S(RegistryKey k, string n) { try { return Convert.ToString(k.GetValue(n) ?? "").Trim('\0', ' '); } catch (Exception) { return ""; } }
        static long I(RegistryKey k, string n) { try { var v = k.GetValue(n); return v is int ? (int)v : v is long ? (long)v : 0; } catch (Exception) { return 0; } }
        static string Unquote(string s) { s = (s ?? "").Trim(); return s.Length >= 2 && s[0] == '"' && s[s.Length - 1] == '"' ? s.Substring(1, s.Length - 2) : s.Trim('"'); }
        static string DirOf(string file) { try { return string.IsNullOrEmpty(file) ? null : Path.GetDirectoryName(Environment.ExpandEnvironmentVariables(file)); } catch (Exception) { return null; } }
        static string ExeOf(string cmd) { string e, a; Split(cmd ?? "", out e, out a); return e; }

        static string Norm(string s) { return new string((s ?? "").ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray()); }
        static bool Same(string a, string b) { string x = Norm(a), y = Norm(b); return x.Length >= 3 && x == y; }
        static bool Matches(string folder, string n1, string n2) { return Same(folder, n1) || (n2.Length > 0 && Same(folder, n2)); }

        // «Telegram Desktop 5.2.3 (x64)» → «Telegram Desktop»
        public static string CleanName(string name)
        {
            string s = Regex.Replace(name ?? "", @"\([^)]*\)|\[[^\]]*\]", " ");
            s = Regex.Replace(s, @"\b(v(ersion)?\s*)?\d+(\.\d+)+\b", " ", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\b(x64|x86|64-bit|32-bit|amd64|arm64)\b", " ", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\s+[-–—]\s*$", "");
            return Regex.Replace(s, @"\s+", " ").Trim(' ', '-', '–', '—');
        }

        // «Google Chrome» при издателе «Google LLC» → «Chrome»
        static string WithoutPublisher(string n1, string publisher)
        {
            foreach (string pb in PublisherNames(publisher))
                if (n1.StartsWith(pb + " ", StringComparison.OrdinalIgnoreCase))
                {
                    string rest = n1.Substring(pb.Length + 1).Trim();
                    return Norm(rest).Length >= 3 ? rest : "";
                }
            return "";
        }

        static List<string> PublisherNames(string publisher)
        {
            var res = new List<string>();
            string s = Regex.Replace(publisher ?? "", @"[,.]?\s*\b(inc|llc|ltd|limited|corp|corporation|co|gmbh|ag|s\.?r\.?o|sa|bv|oy|ab|plc|pty)\b\.?", " ", RegexOptions.IgnoreCase);
            s = Regex.Replace(s, @"\s+", " ").Trim(' ', ',', '.');
            if (Norm(s).Length >= 3) res.Add(s);
            string first = s.Split(' ')[0];
            if (Norm(first).Length >= 3 && !res.Contains(first)) res.Add(first);
            return res;
        }

        static IEnumerable<string> SafeDirs(string dir)
        {
            try { return new DirectoryInfo(dir).GetDirectories().Where(d => (d.Attributes & FileAttributes.ReparsePoint) == 0).Select(d => d.FullName).ToList(); }
            catch (Exception) { return new string[0]; }
        }
        static IEnumerable<string> SafeFiles(string dir, string mask)
        {
            try { return Directory.GetFiles(dir, mask, SearchOption.TopDirectoryOnly); } catch (Exception) { return new string[0]; }
        }

        /// Размер папки или файла (по ссылкам не ходим; больше 200 000 файлов не считаем).
        public static long Size(string path)
        {
            try
            {
                if (File.Exists(path)) return new FileInfo(path).Length;
                long total = 0; int count = 0;
                var stack = new Stack<DirectoryInfo>(); stack.Push(new DirectoryInfo(path));
                while (stack.Count > 0 && count < 200000)
                {
                    var d = stack.Pop();
                    try
                    {
                        foreach (var f in d.GetFiles()) { total += f.Length; count++; }
                        foreach (var s in d.GetDirectories()) if ((s.Attributes & FileAttributes.ReparsePoint) == 0) stack.Push(s);
                    }
                    catch (Exception) { }
                }
                return total;
            }
            catch (Exception) { return 0; }
        }

        // куда ведёт ярлык (через WScript.Shell, как в установщике)
        static object shell;
        static string LinkTarget(string lnk)
        {
            try
            {
                if (shell == null) shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
                object sc = shell.GetType().InvokeMember("CreateShortcut", BindingFlags.InvokeMethod, null, shell, new object[] { lnk });
                return Convert.ToString(sc.GetType().InvokeMember("TargetPath", BindingFlags.GetProperty, null, sc, null)) ?? "";
            }
            catch (Exception) { return ""; }
        }
    }
}
