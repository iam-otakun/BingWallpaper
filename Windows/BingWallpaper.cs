// BingWallpaper for Windows
// A system-tray app that downloads the Bing daily wallpapers, archives them
// under a pictures folder (Pictures\bing-wallpapers unless the user picks
// another one in Settings) and sets the newest one as the desktop
// wallpaper. It is the Windows sibling of BingWallpaper and mirrors
// its architecture: tray-resident, fetch 8 archive entries from Bing's
// HPImageArchive API, download only the images not yet on disk (UHD),
// resolve file names from market metadata (English / bilingual / local),
// keep a small index of what was downloaded, prune old images, and give
// the user explicit feedback on a manual refresh.
//
// Single-file C# (C# 5, .NET Framework 4.8), built with the framework's
// csc.exe — the same recipe as our NetworkSwitch tool. No SDK, no NuGet.
//
// Idea by Fred (Otakun), code by Dash.

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;

[assembly: AssemblyTitle("BingWallpaper")]
[assembly: AssemblyProduct("BingWallpaper for Windows")]
[assembly: AssemblyVersion("2.0.7.0")]
[assembly: AssemblyFileVersion("2.0.7.0")]

namespace BingWallpaperWin
{
    // ------------------------------------------------------------------
    // Data model (mirrors the macOS ImageDescriptor + stored file names)
    // ------------------------------------------------------------------

    public class BingImage
    {
        public string url { get; set; }
        public string startdate { get; set; }
        public string enddate { get; set; }
        public string copyright { get; set; }
        public string copyrightlink { get; set; }
        public string title { get; set; }
    }

    public class BingArchive
    {
        public List<BingImage> images { get; set; }
    }

    public class IndexEntry
    {
        public string StartDate { get; set; }      // yyyyMMdd
        public string FileName { get; set; }       // resolved on-disk name
        public string Copyright { get; set; }
        public string CopyrightLink { get; set; }
        public string Title { get; set; }
        // 2.0.6: the full copyright text captured per market at update
        // time, so the menu title can follow the file-name format at
        // display time. Null for pictures the markets no longer serve.
        public string CopyrightEn { get; set; }    // en-US market
        public string CopyrightZh { get; set; }    // zh-CN market
        public string CopyrightLocal { get; set; } // LocalMarket() market
        public string Key { get; set; }            // OHR image key of the downloaded photo (null in pre-1.0.6 indexes)
    }

    public enum FileNameFormat
    {
        English = 0,
        Bilingual = 1,
        Local = 2
    }

    public enum UpdateOutcome
    {
        Updated,
        UpToDate,
        Failed
    }

    // ------------------------------------------------------------------
    // Settings (HKCU\Software\BingWallpaper) — mirrors macOS Settings
    // ------------------------------------------------------------------

    static class Settings
    {
        private const string KeyPath = @"Software\BingWallpaper";
        private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
        private const string RunValueName = "BingWallpaper";

        private static int GetInt(string name, int fallback)
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(KeyPath))
            {
                if (key == null) return fallback;
                object v = key.GetValue(name);
                if (v is int) return (int)v;
                return fallback;
            }
        }

        private static void SetInt(string name, int value)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(KeyPath))
            {
                key.SetValue(name, value, RegistryValueKind.DWord);
            }
        }

        private static string GetString(string name, string fallback)
        {
            using (RegistryKey key = Registry.CurrentUser.OpenSubKey(KeyPath))
            {
                if (key == null) return fallback;
                string v = key.GetValue(name) as string;
                return v ?? fallback;
            }
        }

        private static void SetString(string name, string value)
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(KeyPath))
            {
                key.SetValue(name, value ?? "", RegistryValueKind.String);
            }
        }

        public static FileNameFormat Format
        {
            // Default follows the system language (the Local format)
            // until the user picks a format in Settings — the same
            // default the macOS app ships.
            get { return (FileNameFormat)GetInt("FileNameFormat", (int)FileNameFormat.Local); }
            set { SetInt("FileNameFormat", (int)value); }
        }

        // UI language pinned in Settings: "" follows the system,
        // "zh-Hans" / "en" pin the interface language (2.0.7 — the
        // three-app rule NASA-APOD 2.1.0 set). Read live every time.
        public static string UILanguage
        {
            get { return GetString("UILanguage", ""); }
            set { SetString("UILanguage", value); }
        }

        // Custom photo folder chosen in Settings; empty = the default
        // Pictures\bing-wallpapers (mirrors macOS imageDownloadPath).
        public static string SaveDirPath
        {
            get { return GetString("SaveDir", ""); }
            set { SetString("SaveDir", value); }
        }

        // 5 / 10 / 50 / 100 days, or 0 = keep forever (macOS KeepImageDuration)
        public static int KeepDays
        {
            get { return GetInt("KeepDays", 50); }
            set { SetInt("KeepDays", value); }
        }

        public static string CurrentStartDate
        {
            get { return GetString("CurrentStartDate", ""); }
            set { SetString("CurrentStartDate", value); }
        }

        public static bool StickEnabled
        {
            get { return GetInt("StickEnabled", 0) != 0; }
            set { SetInt("StickEnabled", value ? 1 : 0); }
        }

        // Check GitHub for a newer release once per launch (default
        // on); the Settings checkbox, with the same wording and the
        // same ask-then-install flow as NetworkSwitch (Fred,
        // 2026-12-02: the three brothers alike).
        public static bool AutoUpdateCheck
        {
            get { return GetInt("AutoUpdateCheck", 1) != 0; }
            set { SetInt("AutoUpdateCheck", value ? 1 : 0); }
        }

        public static DateTime LastUpdate
        {
            get
            {
                string s = GetString("LastUpdate", "");
                DateTime dt;
                if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out dt)) return dt;
                return DateTime.MinValue;
            }
            set { SetString("LastUpdate", value.ToString("o", CultureInfo.InvariantCulture)); }
        }

        public static DateTime LastAppCheck
        {
            get
            {
                string s = GetString("LastAppCheck", "");
                DateTime dt;
                if (DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out dt)) return dt;
                return DateTime.MinValue;
            }
            set { SetString("LastAppCheck", value.ToString("o", CultureInfo.InvariantCulture)); }
        }

        public static bool LaunchAtLogin
        {
            get
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKeyPath))
                {
                    if (key == null) return false;
                    return key.GetValue(RunValueName) != null;
                }
            }
            set
            {
                using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKeyPath))
                {
                    if (value)
                        key.SetValue(RunValueName, "\"" + Application.ExecutablePath + "\"", RegistryValueKind.String);
                    else
                        key.DeleteValue(RunValueName, false);
                }
            }
        }
    }

    // ------------------------------------------------------------------
    // Core: fetch, name, download, index, wallpaper — mirrors the macOS
    // DownloadManager / FileNameResolver / UpdateManager / FileHandler.
    // ------------------------------------------------------------------

    static class Core
    {
        public static string SaveDir
        {
            get
            {
                string custom = Settings.SaveDirPath;
                if (!string.IsNullOrEmpty(custom)) return custom;
                string pictures = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures);
                return Path.Combine(pictures, "bing-wallpapers");
            }
        }

        public static string StateDir
        {
            get
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
                    "BingWallpaper");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                return dir;
            }
        }

        private static string IndexPath { get { return Path.Combine(StateDir, "index.json"); } }
        private static string LogPath { get { return Path.Combine(StateDir, "BingWallpaper.log"); } }

        public static void Log(string message)
        {
            try
            {
                File.AppendAllText(LogPath,
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)
                    + " " + message + Environment.NewLine);
            }
            catch { }
        }

        // ---------------- index ----------------

        public static List<IndexEntry> LoadIndex()
        {
            try
            {
                if (File.Exists(IndexPath))
                {
                    string json = File.ReadAllText(IndexPath);
                    var ser = new JavaScriptSerializer();
                    List<IndexEntry> list = ser.Deserialize<List<IndexEntry>>(json);
                    if (list != null) return list;
                }
            }
            catch (Exception ex) { Log("LoadIndex failed: " + ex.Message); }
            return new List<IndexEntry>();
        }

        public static void SaveIndex(List<IndexEntry> index)
        {
            try
            {
                var ser = new JavaScriptSerializer();
                File.WriteAllText(IndexPath, ser.Serialize(index));
            }
            catch (Exception ex) { Log("SaveIndex failed: " + ex.Message); }
        }

        public static IndexEntry Find(List<IndexEntry> index, string startDate)
        {
            foreach (IndexEntry e in index)
                if (e.StartDate == startDate) return e;
            return null;
        }

        public static bool IsOnDisk(IndexEntry e)
        {
            if (e == null || string.IsNullOrEmpty(e.FileName)) return false;
            return File.Exists(Path.Combine(SaveDir, e.FileName));
        }

        public static List<IndexEntry> OnDiskEntries(List<IndexEntry> index)
        {
            var list = new List<IndexEntry>();
            foreach (IndexEntry e in index)
                if (IsOnDisk(e)) list.Add(e);
            list.Sort(delegate(IndexEntry a, IndexEntry b) { return string.Compare(a.StartDate, b.StartDate, StringComparison.Ordinal); });
            return list;
        }

        // ---------------- HTTP ----------------

        private static HttpClient MakeClient()
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            // The framework default of 2 concurrent connections per
            // host starved this app's bursts of feed requests (they
            // queued behind each other and some timed out — a timed-
            // out market fetch used to cost a picture its proper
            // file name, permanently; found with Fred, 2026-11-30).
            ServicePointManager.DefaultConnectionLimit = 8;
            var client = new HttpClient();
            client.DefaultRequestHeaders.UserAgent.ParseAdd(
                "Mozilla/5.0 (Windows NT 10.0; Win64; x64) BingWallpaper/1.0");
            client.Timeout = TimeSpan.FromSeconds(60);
            return client;
        }

        public static async Task<List<BingImage>> FetchEntries(int count, string market)
        {
            string url = "https://www.bing.com/HPImageArchive.aspx?format=js&n="
                + count.ToString(CultureInfo.InvariantCulture) + "&idx=0";
            if (!string.IsNullOrEmpty(market)) url += "&mkt=" + market;
            using (HttpClient client = MakeClient())
            {
                string json = await client.GetStringAsync(url).ConfigureAwait(false);
                var ser = new JavaScriptSerializer();
                BingArchive archive = ser.Deserialize<BingArchive>(json);
                if (archive == null || archive.images == null) return new List<BingImage>();
                return archive.images;
            }
        }

        public static async Task<byte[]> DownloadBinary(string url)
        {
            using (HttpClient client = MakeClient())
            {
                return await client.GetByteArrayAsync(url).ConfigureAwait(false);
            }
        }

        public static string ImageUrl(BingImage entry)
        {
            return "https://www.bing.com" + entry.url.Replace("1920x1080", "UHD");
        }

        // ---------------- file-name resolution (port of FileNameResolver) ----------------

        public static string ImageKey(string url)
        {
            if (url == null) return null;
            int i = url.IndexOf("OHR.", StringComparison.Ordinal);
            if (i < 0) return null;
            string rest = url.Substring(i + 4);
            int u = rest.IndexOf('_');
            string key = u >= 0 ? rest.Substring(0, u) : rest;
            return key.Length == 0 ? null : key;
        }

        public static string Keywords(string copyright)
        {
            if (string.IsNullOrEmpty(copyright)) return "";
            char[] disallowed = new char[] { '(', ')', '\\', '/', ':', '*', '?', '"', '<', '>' };
            string[] parts = copyright.Split(disallowed);
            string head = "";
            foreach (string p in parts)
            {
                if (p.Length > 0) { head = p; break; }
            }
            string result = head.Replace('，', '_').Replace(',', '_').Replace(' ', '_');
            while (result.Contains("__")) result = result.Replace("__", "_");
            return result.Trim('_');
        }

        private static string DashedDate(string startdate)
        {
            if (startdate == null || startdate.Length != 8) return startdate;
            return startdate.Substring(0, 4) + "-" + startdate.Substring(4, 2) + "-" + startdate.Substring(6, 2);
        }

        private static string BuildName(string startdate, string keywords)
        {
            string name = "Bing_" + DashedDate(startdate);
            if (!string.IsNullOrEmpty(keywords)) name += "_" + keywords;
            return name + ".jpg";
        }

        public static string LocalMarket()
        {
            string name = CultureInfo.CurrentCulture.Name; // e.g. zh-CN, en-US
            string[] known = new string[] {
                "zh-CN","zh-TW","zh-HK","en-US","en-GB","en-AU","en-CA","en-IN","en-NZ",
                "ja-JP","de-DE","fr-FR","fr-CA","es-ES","es-MX","it-IT","pt-BR","pt-PT",
                "ko-KR","ru-RU","nl-NL","pl-PL","sv-SE","da-DK","nb-NO","fi-FI","tr-TR" };
            foreach (string k in known)
                if (string.Equals(k, name, StringComparison.OrdinalIgnoreCase)) return k;
            if (name.StartsWith("zh", StringComparison.OrdinalIgnoreCase)) return "zh-CN";
            return "en-US";
        }

        private static BingImage Match(List<BingImage> entries, string key)
        {
            foreach (BingImage e in entries)
            {
                if (ImageKey(e.url) == key) return e;
                if (ImageKey("https://www.bing.com" + e.url) == key) return e;
            }
            return null;
        }

        // Resolve the display file name for an entry, following the user's
        // naming format. This is a faithful port of the macOS
        // FileNameResolver: markets are matched by the OHR image key,
        // the name's date is the matched market entry's own date, the
        // bilingual name requires the en-US match (its date and Chinese
        // keywords come from the zh-CN entry), so naming never fails a
        // download. A miss (market unreachable or no match) yields the
        // bare <startdate>.jpg — but since 2.0.6 that is a PLACEHOLDER,
        // not a name (Fred's call, 2026-11-30, after a flaky update
        // burned two pictures with it): a later update whose markets
        // do match renames the file to the proper name. Proper names
        // themselves are still never changed.
        public static string ResolveFileName(BingImage entry, FileNameFormat format, Markets mk)
        {
            return ResolveByKey(ImageKey(entry.url), entry.startdate, format, mk)
                ?? (entry.startdate + ".jpg");
        }

        // True while an entry still carries its bare-date placeholder.
        public static bool IsPlaceholder(IndexEntry ie)
        {
            return ie != null && ie.FileName == ie.StartDate + ".jpg";
        }

        // The proper name for an image key, or null when the markets
        // at hand cannot produce one (unreachable or no match).
        public static string ResolveByKey(string key, string startdate, FileNameFormat format, Markets mk)
        {
            if (key == null) return null;
            if (format == FileNameFormat.English)
            {
                if (mk.En == null) return null;
                BingImage m = Match(mk.En, key);
                if (m == null) return null;
                return BuildName(m.startdate, Keywords(m.copyright));
            }
            else if (format == FileNameFormat.Bilingual)
            {
                // A market that failed to load means the bilingual
                // name cannot be formed faithfully; the caller keeps
                // (or gives) the bare-date placeholder instead.
                if (mk.En == null || mk.Zh == null) return null;
                BingImage enEntry = Match(mk.En, key);
                if (enEntry == null) return null;
                string kwEn = Keywords(enEntry.copyright);
                BingImage zhEntry = Match(mk.Zh, key);
                if (zhEntry != null)
                {
                    // Same rule as bing-wallpaper.sh and the macOS
                    // resolver: the date and the Chinese keywords
                    // come from the Chinese-market entry for this
                    // very image, the English keywords follow after
                    // a hyphen.
                    string kwZh = Keywords(zhEntry.copyright);
                    string name = "Bing_" + DashedDate(zhEntry.startdate);
                    if (!string.IsNullOrEmpty(kwZh)) name += "_" + kwZh;
                    if (!string.IsNullOrEmpty(kwEn)) name += string.IsNullOrEmpty(kwZh) ? "_" + kwEn : "-" + kwEn;
                    return name + ".jpg";
                }
                return BuildName(enEntry.startdate, kwEn);
            }
            else
            {
                List<BingImage> local = LocalFeed(mk);
                if (local == null) return null;
                BingImage m = Match(local, key);
                if (m == null) return null;
                return BuildName(m.startdate, Keywords(m.copyright));
            }
        }

        // Rename any on-disk placeholder files whose proper names
        // this update's markets can now resolve (see ResolveFileName
        // for the rule). Best-effort: a name that is taken, or a
        // file that will not move, simply stays a placeholder for
        // the next update to retry.
        private static void HealPlaceholderNames(List<IndexEntry> index, Markets mk)
        {
            bool changed = false;
            foreach (IndexEntry ie in index)
            {
                if (!IsPlaceholder(ie) || !IsOnDisk(ie)) continue;
                string proper = ResolveByKey(ie.Key, ie.StartDate, Settings.Format, mk);
                if (proper == null || proper == ie.FileName) continue;
                string oldPath = Path.Combine(SaveDir, ie.FileName);
                string newPath = Path.Combine(SaveDir, proper);
                if (File.Exists(newPath)) continue;
                try
                {
                    File.Move(oldPath, newPath);
                    Log("Renamed placeholder " + ie.FileName + " -> " + proper);
                    ie.FileName = proper;
                    changed = true;
                }
                catch (Exception ex)
                {
                    Log("Placeholder rename failed for " + ie.StartDate + ": " + ex.Message);
                }
            }
            if (changed) SaveIndex(index);
        }

        // The three market feeds an update needs, fetched ONCE and
        // shared by title capture and file-name resolution. Until
        // 2.0.6 each picture's name resolution fetched en-US and
        // zh-CN again for itself — a burst of a dozen requests per
        // update, of which any single failure silently cost that
        // picture its proper name (the resolver's fallback is a
        // bare-date name, and names are permanent). One fetch per
        // market, retried once, also makes every consumer in the
        // update see the same data.
        public class Markets
        {
            public List<BingImage> En;
            public List<BingImage> Zh;
            public List<BingImage> Local;
        }

        private static async Task<List<BingImage>> FetchMarket(int count, string market)
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                List<BingImage> result = null;
                Exception failure = null;
                try { result = await FetchEntries(count, market).ConfigureAwait(false); }
                catch (Exception ex) { failure = ex; }
                if (failure == null) return result;
                if (attempt == 1) Log("Market fetch failed (" + market + "): " + failure.Message);
                else await Task.Delay(1500).ConfigureAwait(false);
            }
            return null;
        }

        public static async Task<Markets> FetchMarkets()
        {
            var mk = new Markets();
            mk.En = await FetchMarket(8, "en-US").ConfigureAwait(false);
            mk.Zh = await FetchMarket(9, "zh-CN").ConfigureAwait(false);
            string lm = LocalMarket();
            if (lm != "en-US" && lm != "zh-CN")
                mk.Local = await FetchMarket(8, lm).ConfigureAwait(false);
            return mk;
        }

        // The feed that serves the local market: the en-US or zh-CN
        // list itself when the local market is one of those.
        public static List<BingImage> LocalFeed(Markets mk)
        {
            string lm = LocalMarket();
            if (lm == "en-US") return mk.En;
            if (lm == "zh-CN") return mk.Zh;
            return mk.Local;
        }

        // 2.0.6 (Fred): capture the full copyright text in the en-US,
        // zh-CN and local markets for every index entry those markets
        // still serve, so the menu title can follow the file-name
        // format / app language at display time. The filename resolver
        // already fetched these markets per picture and threw the
        // texts away; the primary feed alone stores only one language
        // (whichever Bing guessed from the exit IP), which is why the
        // title used to ignore the format setting entirely. Fetched
        // once per update, matched by OHR key, best-effort: any
        // failure leaves stored texts untouched and never fails the
        // update. Pictures older than the markets' window keep what
        // they have — the same "fixed at download time" rule the
        // file names follow.
        public static async Task CaptureTitles(List<IndexEntry> index, Markets mk)
        {
            try
            {
                List<BingImage> en = mk.En, zh = mk.Zh, local = mk.Local;
                string lm = LocalMarket();
                if (lm != "en-US" && lm != "zh-CN")
                {
                    try { local = await FetchEntries(8, lm).ConfigureAwait(false); } catch { }
                }
                foreach (IndexEntry ie in index)
                {
                    if (string.IsNullOrEmpty(ie.Key)) continue;
                    BingImage m;
                    if (en != null && (m = Match(en, ie.Key)) != null) ie.CopyrightEn = m.copyright;
                    if (zh != null && (m = Match(zh, ie.Key)) != null) ie.CopyrightZh = m.copyright;
                    if (local != null && (m = Match(local, ie.Key)) != null) ie.CopyrightLocal = m.copyright;
                    if (lm == "en-US" && ie.CopyrightEn != null) ie.CopyrightLocal = ie.CopyrightEn;
                    else if (lm == "zh-CN" && ie.CopyrightZh != null) ie.CopyrightLocal = ie.CopyrightZh;
                }
            }
            catch (Exception ex)
            {
                Log("CaptureTitles failed: " + ex.Message);
            }
        }

        // ---------------- update flow (port of UpdateManager.update) ----------------

        public static async Task<UpdateOutcome> Update()
        {
            List<BingImage> entries;
            try
            {
                entries = await FetchEntries(8, null).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log("Fetch entries failed: " + ex.Message);
                return UpdateOutcome.Failed;
            }
            if (entries.Count == 0) return UpdateOutcome.Failed;

            if (!Directory.Exists(SaveDir)) Directory.CreateDirectory(SaveDir);
            List<IndexEntry> index = LoadIndex();

            // Merge fresh metadata into the index (the descriptor store).
            foreach (BingImage e in entries)
            {
                IndexEntry existing = Find(index, e.startdate);
                if (existing == null)
                {
                    var created = new IndexEntry();
                    created.StartDate = e.startdate;
                    created.FileName = null;
                    created.Key = ImageKey(e.url);
                    created.Copyright = e.copyright;
                    created.CopyrightLink = e.copyrightlink;
                    created.Title = e.title;
                    index.Add(created);
                }
                else
                {
                    existing.Copyright = e.copyright;
                    existing.CopyrightLink = e.copyrightlink;
                    existing.Title = e.title;
                    // Backfill the image key for entries written before
                    // 1.0.6. The primary feed is the same market these
                    // photos were downloaded from, so its same-date entry
                    // is the same photo (the trust this loop already
                    // places in the copyright refresh above).
                    if (string.IsNullOrEmpty(existing.Key)) existing.Key = ImageKey(e.url);
                }
            }

            Markets mk = await FetchMarkets().ConfigureAwait(false);
            await CaptureTitles(index, mk).ConfigureAwait(false);
            HealPlaceholderNames(index, mk);

            var newEntries = new List<BingImage>();
            foreach (BingImage e in entries)
            {
                IndexEntry ie = Find(index, e.startdate);
                if (!IsOnDisk(ie)) newEntries.Add(e);
            }

            int successes = 0;
            foreach (BingImage e in newEntries)
            {
                try
                {
                    IndexEntry ie = Find(index, e.startdate);
                    if (string.IsNullOrEmpty(ie.FileName) || IsPlaceholder(ie))
                    {
                        ie.FileName = ResolveFileName(e, Settings.Format, mk);
                        SaveIndex(index); // remember the name first, like macOS
                    }
                    byte[] data = await DownloadBinary(ImageUrl(e)).ConfigureAwait(false);
                    string path = Path.Combine(SaveDir, ie.FileName);
                    if (!File.Exists(path))
                    {
                        // Write via a temp file so a partial download never
                        // poses as a finished wallpaper.
                        string tmp = path + ".part";
                        File.WriteAllBytes(tmp, data);
                        File.Move(tmp, path);
                    }
                    successes++;
                }
                catch (Exception ex)
                {
                    Log("Download failed for " + e.startdate + ": " + ex.Message);
                }
            }

            SaveIndex(index);
            if (newEntries.Count == 0 || successes > 0) Settings.LastUpdate = DateTime.Now;
            Cleanup(index);
            SaveIndex(index);

            if (newEntries.Count == 0) return UpdateOutcome.UpToDate;
            if (successes == 0) return UpdateOutcome.Failed;

            List<IndexEntry> onDisk = OnDiskEntries(index);
            if (onDisk.Count > 0 && !Settings.StickEnabled)
            {
                // Stick mode: new photos are still downloaded and archived,
                // but the wallpaper stays on the pinned picture.
                IndexEntry newest = onDisk[onDisk.Count - 1];
                SetWallpaper(Path.Combine(SaveDir, newest.FileName));
                Settings.CurrentStartDate = newest.StartDate;
            }
            return UpdateOutcome.Updated;
        }

        // Reset Database (mirrors the macOS Settings button): drop
        // every index record older than today and delete its file.
        // The caller triggers an update right after, which refills
        // the archive from Bing's recent-days window.
        public static bool ResetDatabase()
        {
            try
            {
                List<IndexEntry> index = LoadIndex();
                string today = DateTime.Today.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
                for (int i = index.Count - 1; i >= 0; i--)
                {
                    IndexEntry e = index[i];
                    if (string.Compare(e.StartDate, today, StringComparison.Ordinal) < 0)
                    {
                        try
                        {
                            if (IsOnDisk(e)) File.Delete(Path.Combine(SaveDir, e.FileName));
                        }
                        catch (Exception ex) { Log("ResetDatabase delete failed: " + ex.Message); }
                        index.RemoveAt(i);
                    }
                }
                SaveIndex(index);
                return true;
            }
            catch (Exception ex)
            {
                Log("ResetDatabase failed: " + ex.Message);
                return false;
            }
        }

        private static void Cleanup(List<IndexEntry> index)
        {
            int keep = Settings.KeepDays;
            if (keep <= 0) return; // keep forever
            string threshold = DateTime.Today.AddDays(-keep).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
            for (int i = index.Count - 1; i >= 0; i--)
            {
                IndexEntry e = index[i];
                bool pinned = Settings.StickEnabled && e.StartDate == Settings.CurrentStartDate;
                if (string.Compare(e.StartDate, threshold, StringComparison.Ordinal) <= 0 && !pinned)
                {
                    try
                    {
                        if (IsOnDisk(e)) File.Delete(Path.Combine(SaveDir, e.FileName));
                    }
                    catch (Exception ex) { Log("Cleanup delete failed: " + ex.Message); }
                    index.RemoveAt(i);
                }
            }
        }

        // ---------------- wallpaper ----------------

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern bool SystemParametersInfo(int uAction, int uParam, string lpvParam, int fuWinIni);

        public static bool SetWallpaper(string path)
        {
            // Preferred: IDesktopWallpaper, per monitor (Windows 8+).
            try
            {
                var dw = (IDesktopWallpaper)new DesktopWallpaperClass();
                uint count = 0;
                dw.GetMonitorDevicePathCount(out count);
                if (count == 0)
                {
                    dw.SetWallpaper(null, path);
                }
                else
                {
                    for (uint i = 0; i < count; i++)
                    {
                        string monitorId = null;
                        dw.GetMonitorDevicePathAt(i, out monitorId);
                        dw.SetWallpaper(monitorId, path);
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                Log("IDesktopWallpaper failed, falling back: " + ex.Message);
            }
            try
            {
                const int SPI_SETDESKWALLPAPER = 20;
                const int SPIF_UPDATEINIFILE = 0x01;
                const int SPIF_SENDWININICHANGE = 0x02;
                return SystemParametersInfo(SPI_SETDESKWALLPAPER, 0, path, SPIF_UPDATEINIFILE | SPIF_SENDWININICHANGE);
            }
            catch (Exception ex)
            {
                Log("SystemParametersInfo failed: " + ex.Message);
                return false;
            }
        }
    }

    // IDesktopWallpaper (partial declaration: only the leading methods, in
    // vtable order, which are the ones this app calls).
    [ComImport, Guid("C2CF3110-460E-4fc1-B9D0-8A1C0C9CC4BD")]
    class DesktopWallpaperClass { }

    [ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B"),
     InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IDesktopWallpaper
    {
        [PreserveSig] int SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitorID,
                                       [MarshalAs(UnmanagedType.LPWStr)] string wallpaper);
        [PreserveSig] int GetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitorID,
                                       [MarshalAs(UnmanagedType.LPWStr)] out string wallpaper);
        [PreserveSig] int GetMonitorDevicePathAt(uint monitorIndex,
                                                 [MarshalAs(UnmanagedType.LPWStr)] out string monitorID);
        [PreserveSig] int GetMonitorDevicePathCount(out uint count);
    }

    public class ReleaseInfo
    {
        public string Tag;
        public Version Version;
        public string ZipUrl;
    }

    // ------------------------------------------------------------------
    // Self-update from GitHub Releases: check the latest release of
    // iam-otakun/BingWallpaper, download its zip, then swap
    // the running exe (rename it to .old, copy the new one in, relaunch
    // with --updated so the new instance waits for the old one's mutex).
    // Any failure before the swap leaves the install untouched.
    // ------------------------------------------------------------------

    public static class AppUpdate
    {
        private const string LatestUrl = "https://api.github.com/repos/iam-otakun/BingWallpaper/releases/latest";

        public static Version CurrentVersion
        {
            get { return Assembly.GetExecutingAssembly().GetName().Version; }
        }

        public static async Task<ReleaseInfo> FetchLatest()
        {
            try
            {
                string json;
                using (var client = new HttpClient())
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, LatestUrl);
                    req.Headers.TryAddWithoutValidation("User-Agent", "BingWallpaper-Windows/" + CurrentVersion.ToString());
                    req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");
                    HttpResponseMessage resp = await client.SendAsync(req).ConfigureAwait(false);
                    if (!resp.IsSuccessStatusCode)
                    {
                        Core.Log("Update check failed: HTTP " + (int)resp.StatusCode);
                        return null;
                    }
                    json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                }
                var ser = new JavaScriptSerializer();
                var root = ser.Deserialize<Dictionary<string, object>>(json);
                object tagObj;
                if (!root.TryGetValue("tag_name", out tagObj)) return null;
                string tag = tagObj as string;
                if (string.IsNullOrEmpty(tag)) return null;
                Version ver;
                if (!Version.TryParse(tag.TrimStart('v', 'V'), out ver)) return null;
                string zip = null;
                object assetsObj;
                if (root.TryGetValue("assets", out assetsObj))
                {
                    var assets = assetsObj as System.Collections.ArrayList;
                    if (assets != null)
                    {
                        foreach (object a in assets)
                        {
                            var d = a as Dictionary<string, object>;
                            if (d == null) continue;
                            object nameObj, urlObj;
                            string name = d.TryGetValue("name", out nameObj) ? nameObj as string : null;
                            if (name != null
                                && name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
                                && d.TryGetValue("browser_download_url", out urlObj))
                            {
                                zip = urlObj as string;
                                break;
                            }
                        }
                    }
                }
                if (zip == null) return null;
                var info = new ReleaseInfo();
                info.Tag = tag;
                info.Version = ver;
                info.ZipUrl = zip;
                return info;
            }
            catch (Exception ex)
            {
                Core.Log("Update check failed: " + ex.Message);
                return null;
            }
        }

        // Download the release zip and extract the new exe into the
        // state dir; returns the staged exe path, or null on failure.
        public static async Task<string> Stage(ReleaseInfo rel)
        {
            try
            {
                string dir = Path.Combine(Core.StateDir, "update");
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
                Directory.CreateDirectory(dir);
                byte[] zipBytes = await Core.DownloadBinary(rel.ZipUrl).ConfigureAwait(false);
                string zipPath = Path.Combine(dir, "pkg.zip");
                File.WriteAllBytes(zipPath, zipBytes);
                string extract = Path.Combine(dir, "extract");
                ZipFile.ExtractToDirectory(zipPath, extract);
                string exe = FindExe(extract);
                if (exe == null)
                {
                    Core.Log("Update package has no BingWallpaper.exe");
                    return null;
                }
                var fi = new FileInfo(exe);
                if (fi.Length < 50000)
                {
                    Core.Log("Staged exe looks too small: " + fi.Length);
                    return null;
                }
                return exe;
            }
            catch (Exception ex)
            {
                Core.Log("Update staging failed: " + ex.Message);
                return null;
            }
        }

        private static string FindExe(string dir)
        {
            string direct = Path.Combine(dir, "BingWallpaper.exe");
            if (File.Exists(direct)) return direct;
            foreach (string f in Directory.GetFiles(dir, "BingWallpaper.exe", SearchOption.AllDirectories))
                return f;
            return null;
        }

        // A running exe can be renamed but not overwritten: move the
        // current one to .old, copy the staged one into its place and
        // relaunch. If the copy fails, the .old is moved back first.
        public static bool SwapAndRelaunch(string stagedExe)
        {
            string exePath = Application.ExecutablePath;
            string oldPath = exePath + ".old";
            try
            {
                if (File.Exists(oldPath)) File.Delete(oldPath);
                File.Move(exePath, oldPath);
                try
                {
                    File.Copy(stagedExe, exePath);
                }
                catch
                {
                    File.Move(oldPath, exePath);
                    throw;
                }
                System.Diagnostics.Process.Start(exePath, "--updated");
                return true;
            }
            catch (Exception ex)
            {
                Core.Log("Update swap failed: " + ex.Message);
                return false;
            }
        }

        // Remove the previous exe and any staged leftovers at startup.
        public static void CleanupOld()
        {
            try
            {
                string oldPath = Application.ExecutablePath + ".old";
                if (File.Exists(oldPath)) File.Delete(oldPath);
                string dir = Path.Combine(Core.StateDir, "update");
                if (Directory.Exists(dir)) Directory.Delete(dir, true);
            }
            catch { }
        }
    }

    // ------------------------------------------------------------------
    // Menu preview card — mirrors the macOS menu's ImageSelectorView:
    // the current picture with a previous/next arrow button on each
    // side. Hosted in the tray menu through a ToolStripControlHost;
    // clicks on the buttons do not close the menu, like macOS.
    // ------------------------------------------------------------------

    class PreviewCard : UserControl
    {
        public Button PrevButton;
        public Button NextButton;
        private PictureBox pic;

        public PreviewCard()
        {
            Width = 320;
            Height = 146;
            // Without a minimum size, the ToolStripControlHost measure
            // cycle collapses this card to 60x0 (the two docked arrow
            // buttons side by side, no height): a control that only
            // holds docked children reports a preferred size of next
            // to nothing before it has ever been shown, the host then
            // applies that size back, and the card never appears in
            // the menu at all. Found the hard way in the 2.0.4 test.
            MinimumSize = new Size(320, 146);
            BackColor = Color.Black;

            // Arrow bars: white ground, dark arrows — the swap Fred
            // asked for on 2026-12-01. The menu around the card is
            // white, so dark bars read as two black slabs pasted on
            // it; white bars blend into the menu and the picture
            // sits in the middle on its own. A light grey on hover
            // still marks the bar as clickable.
            PrevButton = new Button();
            PrevButton.Text = "◀";
            PrevButton.Dock = DockStyle.Left;
            PrevButton.Width = 30;
            PrevButton.FlatStyle = FlatStyle.Flat;
            PrevButton.BackColor = Color.White;
            PrevButton.ForeColor = Color.FromArgb(45, 45, 45);
            PrevButton.FlatAppearance.BorderSize = 0;
            PrevButton.FlatAppearance.MouseOverBackColor = Color.FromArgb(235, 235, 235);
            PrevButton.FlatAppearance.MouseDownBackColor = Color.FromArgb(220, 220, 220);
            PrevButton.Font = new Font("Segoe UI", 10f);
            Controls.Add(PrevButton);

            NextButton = new Button();
            NextButton.Text = "▶";
            NextButton.Dock = DockStyle.Right;
            NextButton.Width = 30;
            NextButton.FlatStyle = FlatStyle.Flat;
            NextButton.BackColor = Color.White;
            NextButton.ForeColor = Color.FromArgb(45, 45, 45);
            NextButton.FlatAppearance.BorderSize = 0;
            NextButton.FlatAppearance.MouseOverBackColor = Color.FromArgb(235, 235, 235);
            NextButton.FlatAppearance.MouseDownBackColor = Color.FromArgb(220, 220, 220);
            NextButton.Font = new Font("Segoe UI", 10f);
            Controls.Add(NextButton);

            pic = new PictureBox();
            pic.Dock = DockStyle.Fill;
            pic.SizeMode = PictureBoxSizeMode.Zoom;
            pic.BackColor = Color.Black;
            Controls.Add(pic);
            pic.BringToFront();
        }

        // Load via a stream copy so the archive file is never locked.
        public void SetImage(string path)
        {
            System.Drawing.Image next = null;
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                try
                {
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var tmp = System.Drawing.Image.FromStream(fs))
                    {
                        next = new Bitmap(tmp);
                    }
                }
                catch { next = null; }
            }
            System.Drawing.Image old = pic.Image;
            pic.Image = next;
            if (old != null) old.Dispose();
        }
    }

    // The "new version available" prompt, mirroring the macOS alert:
    // its title, a body naming the current and new versions, and its
    // two buttons Update / Later (MessageBox cannot label buttons).
    class UpdatePromptForm : Form
    {
        public UpdatePromptForm(Version current, ReleaseInfo rel)
        {
            Text = L.UPD_TITLE;
            // Every titled window carries the program icon, in all
            // three apps alike (Fred, 2026-12-02: consistency).
            try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(360, 150);
            Font = L.UIFont(9f);

            var body = new Label();
            body.Text = string.Format(L.UPD_BODY_FMT, current.ToString(3), rel.Version.ToString(3));
            body.Location = new Point(16, 16);
            body.Size = new Size(328, 70);
            Controls.Add(body);

            var btnUpdate = new Button();
            btnUpdate.Text = L.UPD_UPDATE;
            btnUpdate.Location = new Point(168, 104);
            btnUpdate.Size = new Size(84, 28);
            btnUpdate.DialogResult = DialogResult.OK;
            Controls.Add(btnUpdate);
            AcceptButton = btnUpdate;

            var btnLater = new Button();
            btnLater.Text = L.UPD_LATER;
            btnLater.Location = new Point(260, 104);
            btnLater.Size = new Size(84, 28);
            btnLater.DialogResult = DialogResult.Cancel;
            Controls.Add(btnLater);
            CancelButton = btnLater;
        }
    }

    // ------------------------------------------------------------------
    // Tray application — mirrors MenuController: preview card plus a
    // description/copyright line, Open Photo Folder, Refresh Images
    // (with feedback), Today, Settings, Quit. A timer re-checks the
    // 3-hour fetch schedule (the UpdateScheduleManager role).
    // ------------------------------------------------------------------

    // ------------------------------------------------------------------
    // UI strings, bilingual (zh / en) — the same pattern as
    // NetworkSwitch: the BINGWALLPAPER_LANG environment variable wins
    // when set, otherwise the Windows UI language decides; zh* gets
    // Chinese, everything else English. Brand names ("BingWallpaper",
    // "Idea: Otakun", "Coding: Dash", "GitHub Repository") are not
    // translated, exactly as in the sibling apps.
    // ------------------------------------------------------------------

    static class L
    {
        public static bool Zh;
        public static string ABOUT_TITLE, VERSION_FMT, CLOSE;
        public static string NO_IMAGE, STICK, OPEN_FOLDER, REFRESH;
        public static string TODAY, SETTINGS, CHECK_UPDATES, ABOUT_MENU, QUIT;
        public static string REFRESH_OK, REFRESH_UPTODATE, REFRESH_FAIL;
        public static string UPD_TITLE, UPD_BODY_FMT, UPD_UPDATE, UPD_LATER;
        public static string UPTODATE_TITLE, UPTODATE_BODY, CHECKFAIL_TITLE, CHECKFAIL_BODY;
        public static string DLFAIL_TITLE, DLFAIL_BODY, INSTALL_FAIL, INSTALL_FAIL_TITLE;
        public static string SET_TITLE_FMT, FMT_LABEL, FMT_ENGLISH, FMT_BILINGUAL, FMT_LOCAL;
        public static string KEEP_LABEL, KEEP_DAYS_FMT, KEEP_FOREVER, LAUNCH_LOGIN, AUTOUPDATE_TXT;
        public static string PHOTOS_LABEL, RESET_DB, RESET_FAIL;
        public static string UI_LANG_LABEL, UI_LANG_SYSTEM;

        static L() { ReloadLanguage(); }

        // UI font follows the UI language (NASA-APOD 2.1.0 rule):
        // Segoe UI for English, Microsoft YaHei UI for Chinese —
        // YaHei's Latin glyphs are wide and crude in English text.
        public static Font UIFont(float size) { return new Font(Zh ? "Microsoft YaHei UI" : "Segoe UI", size); }
        public static Font UIFont(float size, FontStyle style) { return new Font(Zh ? "Microsoft YaHei UI" : "Segoe UI", size, style); }

        // The interface language is the user's choice, not the
        // operating system's (Fred, 2026-12-02; NASA-APOD 2.1.0 set
        // the pattern for all three apps): a language pinned in
        // Settings wins, then the BINGWALLPAPER_LANG override, then
        // the system UI culture. Re-running the whole string table
        // is what makes a switch in Settings land at once.
        public static void ReloadLanguage()
        {
            string lang = Settings.UILanguage;
            if (lang == "zh-Hans") lang = "zh";
            else if (lang == "en") lang = "en";
            else lang = null;
            if (string.IsNullOrEmpty(lang)) lang = Environment.GetEnvironmentVariable("BINGWALLPAPER_LANG");
            if (string.IsNullOrEmpty(lang)) lang = CultureInfo.CurrentUICulture.Name;
            Zh = lang != null && lang.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            if (Zh)
            {
                ABOUT_TITLE = "关于"; VERSION_FMT = "版本 {0}"; CLOSE = "关闭";
                NO_IMAGE = "（还没有图片）"; STICK = "固定当前图片"; OPEN_FOLDER = "打开图片文件夹"; REFRESH = "刷新图片";
                TODAY = "今天"; SETTINGS = "设置…";
                CHECK_UPDATES = "检查更新..."; ABOUT_MENU = "关于…"; QUIT = "退出";
                REFRESH_OK = "更新成功！"; REFRESH_UPTODATE = "已是最新！"; REFRESH_FAIL = "更新失败！";
                UPD_TITLE = "BingWallpaper 有新版本";
                UPD_BODY_FMT = "现在更新吗？\n当前版本：{0}\n新版本：{1}";
                UPD_UPDATE = "更新"; UPD_LATER = "稍后";
                UPTODATE_TITLE = "BingWallpaper 已是最新版本"; UPTODATE_BODY = "没有可用的新版本";
                CHECKFAIL_TITLE = "无法检查更新";
                CHECKFAIL_BODY = "连不上更新服务器，请检查网络连接后稍后再试。";
                DLFAIL_TITLE = "更新下载失败";
                DLFAIL_BODY = "新版本没能下载下来，请稍后再试。";
                INSTALL_FAIL = "更新没能安装上，你现在的版本没有动。";
                INSTALL_FAIL_TITLE = "更新失败";
                SET_TITLE_FMT = "BingWallpaper v{0}"; FMT_LABEL = "文件名格式：";
                FMT_ENGLISH = "默认（英文名）"; FMT_BILINGUAL = "双语（中文 + 英文）"; FMT_LOCAL = "本地语言（跟随系统）";
                KEEP_LABEL = "图片保留："; KEEP_DAYS_FMT = "{0} 天"; KEEP_FOREVER = "永久";
                LAUNCH_LOGIN = "开机自动启动";
                AUTOUPDATE_TXT = "自动检查更新（确认后自动安装）";
                PHOTOS_LABEL = "图片位置："; RESET_DB = "重置数据库"; RESET_FAIL = "重置数据库失败";
                UI_LANG_LABEL = "界面语言："; UI_LANG_SYSTEM = "跟随系统";
            }
            else
            {
                ABOUT_TITLE = "About"; VERSION_FMT = "Version {0}"; CLOSE = "Close";
                NO_IMAGE = "(no image yet)"; STICK = "Stick With This Picture"; OPEN_FOLDER = "Open Photo Folder"; REFRESH = "Refresh Images";
                TODAY = "Today"; SETTINGS = "Settings…";
                CHECK_UPDATES = "Check for Updates..."; ABOUT_MENU = "About…"; QUIT = "Quit";
                REFRESH_OK = "Update successfully!"; REFRESH_UPTODATE = "Up to date!"; REFRESH_FAIL = "Update failed!";
                UPD_TITLE = "New version of BingWallpaper available";
                UPD_BODY_FMT = "Do you want to update now?\nCurrent version: {0}\nNew version: {1}";
                UPD_UPDATE = "Update"; UPD_LATER = "Later";
                UPTODATE_TITLE = "BingWallpaper already up to date"; UPTODATE_BODY = "There is no new version of BingWallpaper available";
                CHECKFAIL_TITLE = "Couldn't check for updates";
                CHECKFAIL_BODY = "The update server could not be reached. Check your network connection and try again later.";
                DLFAIL_TITLE = "Update download failed";
                DLFAIL_BODY = "The new version could not be downloaded. Please try again later.";
                INSTALL_FAIL = "The update could not be installed. Your current version is untouched.";
                INSTALL_FAIL_TITLE = "Update failed";
                SET_TITLE_FMT = "BingWallpaper v{0}"; FMT_LABEL = "File name format:";
                FMT_ENGLISH = "Default (English name)"; FMT_BILINGUAL = "Bilingual (Chinese + English)"; FMT_LOCAL = "Local language (system)";
                KEEP_LABEL = "Keep images for:"; KEEP_DAYS_FMT = "{0} days"; KEEP_FOREVER = "Forever";
                LAUNCH_LOGIN = "Launch at login";
                AUTOUPDATE_TXT = "Auto-check for updates (asks, then installs)";
                PHOTOS_LABEL = "Image location:"; RESET_DB = "Reset Database"; RESET_FAIL = "Failed to reset Database";
                UI_LANG_LABEL = "UI language:"; UI_LANG_SYSTEM = "Follow system";
            }
        }
    }

    // ---------------- about dialog ----------------
    // The house About, shared by all three Windows tray apps:
    // name, version, Idea: Otakun, Coding: Dash, and a link labelled
    // "GitHub Repository" (never the raw URL as the link text).
    class AboutForm : Form
    {
        public AboutForm()
        {
            Text = L.ABOUT_TITLE;
            try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(340, 196);
            Font = L.UIFont(9f);

            var title = new Label();
            title.Text = "BingWallpaper";
            title.Font = L.UIFont(12f, FontStyle.Bold);
            title.Location = new Point(16, 14);
            title.Size = new Size(308, 24);
            Controls.Add(title);

            var ver = new Label();
            ver.Text = string.Format(L.VERSION_FMT, Assembly.GetExecutingAssembly().GetName().Version.ToString(3));
            ver.Location = new Point(16, 46);
            ver.Size = new Size(308, 18);
            Controls.Add(ver);

            var idea = new Label();
            idea.Text = "Idea: Otakun";
            idea.Location = new Point(16, 78);
            idea.Size = new Size(308, 18);
            Controls.Add(idea);

            var coding = new Label();
            coding.Text = "Coding: Dash";
            coding.Location = new Point(16, 100);
            coding.Size = new Size(308, 18);
            Controls.Add(coding);

            var link = new LinkLabel();
            link.Text = "GitHub Repository";
            link.Location = new Point(16, 128);
            link.Size = new Size(308, 18);
            link.LinkClicked += delegate { System.Diagnostics.Process.Start("https://github.com/iam-otakun/BingWallpaper"); };
            Controls.Add(link);

            var btn = new Button();
            btn.Text = L.CLOSE;
            btn.Location = new Point(244, 158);
            btn.Size = new Size(80, 28);
            btn.DialogResult = DialogResult.OK;
            Controls.Add(btn);
            AcceptButton = btn;
            CancelButton = btn;
        }
    }

    class TrayApp : ApplicationContext
    {
        private NotifyIcon tray;
        private Label countLabel;
        private ToolStripControlHost countHost;
        private Label titleLabel;
        private ToolStripMenuItem refreshItem;
        private ToolStripMenuItem stickItem;
        private ToolStripMenuItem updateItem;
        private ToolStripMenuItem todayItem;
        private ToolStripMenuItem openItem;
        private ToolStripMenuItem settingsItem;
        private ToolStripMenuItem aboutItem;
        private ToolStripMenuItem quitItem;
        private PreviewCard card;
        private ReleaseInfo pendingUpdate;
        private bool checkingUpdate;
        private System.Windows.Forms.Timer timer;
        private System.Windows.Forms.Timer pollTimer;
        private bool updating;
        private bool settingsOpen;
        private volatile bool showSettingsRequested;
        private EventWaitHandle showSettingsEvent;

        public TrayApp()
        {
            tray = new NotifyIcon();
            tray.Text = "BingWallpaper";
            try { tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); }
            catch { tray.Icon = SystemIcons.Application; }
            tray.Visible = true;
            tray.DoubleClick += delegate { OpenPhotoFolder(); };

            // Menu layout mirrors macOS: [preview card + text line] /
            // [Stick] / [Open Photo Folder, Refresh Images, Today] /
            // [Settings…, Check for Updates..., About…, Quit].
            var menu = new ContextMenuStrip();

            card = new PreviewCard();
            card.PrevButton.Click += delegate { StepDay(-1); };
            card.NextButton.Click += delegate { StepDay(1); };
            var cardHost = new ToolStripControlHost(card);
            cardHost.AutoSize = false;
            cardHost.Size = new Size(320, 146);
            cardHost.Padding = Padding.Empty;
            cardHost.Margin = new Padding(0, 0, 0, 2);
            menu.Items.Add(cardHost);

            // Position line between the card and the picture name:
            // "X / Y" — where the current picture sits in the valid
            // on-disk archive (see UpdateNavState). A hosted label,
            // not a menu item: a disabled menu item's text rendered
            // left-aligned no matter what TextAlign said, while the
            // macOS counter is a centred label — Fred asked for the
            // two to match (2026-11-30), so both are now a grey
            // label as wide as the card with the text centred in it.
            countLabel = new Label();
            countLabel.AutoSize = false;
            countLabel.Size = new Size(320, 18);
            countLabel.TextAlign = ContentAlignment.MiddleCenter;
            countLabel.Font = new Font("Segoe UI", 8.5f);
            countLabel.ForeColor = Color.FromArgb(100, 100, 100);
            // White, like the rest of the menu: the default label
            // background (SystemColors.Control) painted the whole
            // row grey — Fred, 2026-12-02.
            countLabel.BackColor = Color.White;
            countHost = new ToolStripControlHost(countLabel);
            countHost.AutoSize = false;
            countHost.Size = new Size(320, 18);
            countHost.Padding = Padding.Empty;
            countHost.Margin = new Padding(0, 0, 0, 2);
            menu.Items.Add(countHost);

            // The title is a hosted label, not a menu item: a menu
            // item never wraps, so a long copyright line stretched
            // the whole menu far beyond the preview card and left a
            // slab of white space beside the card (Fred, 2026-11-30).
            // The label is capped at the card's width, wraps onto as
            // many lines as it needs, and the menu grows taller
            // instead of wider — the macOS menu's behaviour. It still
            // opens the copyright link on click, as the item did.
            titleLabel = new Label();
            titleLabel.AutoSize = true;
            titleLabel.MaximumSize = new Size(320, 0);
            titleLabel.Text = L.NO_IMAGE;
            titleLabel.Font = SystemFonts.MenuFont;
            titleLabel.ForeColor = Color.FromArgb(30, 30, 30);
            titleLabel.Cursor = Cursors.Hand;
            titleLabel.Padding = new Padding(0, 3, 0, 3);
            titleLabel.Click += delegate { OpenCopyrightLink(); };
            // White at rest, like the counter row above it and the
            // rest of the menu: the default label background painted
            // the row grey until the first hover (Fred, 2026-12-02 —
            // the counter row's fix should have swept this row too).
            titleLabel.BackColor = Color.White;
            titleLabel.MouseEnter += delegate { titleLabel.BackColor = Color.FromArgb(225, 238, 252); };
            titleLabel.MouseLeave += delegate { titleLabel.BackColor = Color.White; };
            var titleHost = new ToolStripControlHost(titleLabel);
            titleHost.Padding = Padding.Empty;
            titleHost.Margin = new Padding(0, 0, 0, 2);
            menu.Items.Add(titleHost);

            menu.Items.Add(new ToolStripSeparator());

            stickItem = new ToolStripMenuItem(L.STICK);
            stickItem.Checked = Settings.StickEnabled;
            stickItem.Click += delegate { ToggleStick(); };
            menu.Items.Add(stickItem);

            menu.Items.Add(new ToolStripSeparator());

            openItem = new ToolStripMenuItem(L.OPEN_FOLDER);
            openItem.Click += delegate { OpenPhotoFolder(); };
            menu.Items.Add(openItem);

            refreshItem = new ToolStripMenuItem(L.REFRESH);
            refreshItem.Click += async delegate { await RefreshWithFeedback(); };
            menu.Items.Add(refreshItem);

            todayItem = new ToolStripMenuItem(L.TODAY);
            todayItem.Click += delegate { JumpToToday(); };
            menu.Items.Add(todayItem);

            menu.Items.Add(new ToolStripSeparator());

            settingsItem = new ToolStripMenuItem(L.SETTINGS);
            settingsItem.Click += delegate { ShowSettings(); };
            menu.Items.Add(settingsItem);

            updateItem = new ToolStripMenuItem(L.CHECK_UPDATES);
            updateItem.Click += async delegate { await CheckForUpdates(true); };
            menu.Items.Add(updateItem);

            aboutItem = new ToolStripMenuItem(L.ABOUT_MENU);
            aboutItem.Click += delegate
            {
                using (var f = new AboutForm()) f.ShowDialog();
            };
            menu.Items.Add(aboutItem);

            quitItem = new ToolStripMenuItem(L.QUIT);
            quitItem.Click += delegate { ExitThread(); };
            menu.Items.Add(quitItem);

            menu.Opening += delegate { RefreshTitle(); };
            tray.ContextMenuStrip = menu;

            EnsureWallpaperCurrent();
            RefreshTitle();
            StartShowSettingsListener();

            // Startup fetch, on the macOS schedule: fetch when the last
            // update is at least 3 hours old; the 30-minute timer below
            // re-checks the same condition (and retries after failures).
            if (DateTime.Now - Settings.LastUpdate >= TimeSpan.FromHours(3))
            {
                var ignored = SilentUpdate();
            }

            timer = new System.Windows.Forms.Timer();
            timer.Interval = 30 * 60 * 1000;
            timer.Tick += delegate
            {
                if (DateTime.Now - Settings.LastUpdate >= TimeSpan.FromHours(3))
                {
                    var ignored = SilentUpdate();
                }
            };
            timer.Start();

            // Self-update: clear the previous exe left by a swap, then
            // quietly check GitHub once per launch, like macOS — when
            // the Settings auto-check is on; a found update surfaces
            // as the same dialog a manual check shows.
            AppUpdate.CleanupOld();
            if (Settings.AutoUpdateCheck)
            {
                var ignoredCheck = CheckForUpdates(false);
            }

            // Hidden self-test, never active in normal use: with the
            // BINGWALLPAPER_SELFTEST environment variable set, shortly
            // after launch the tray menu is shown once, inventoried to
            // a log and photographed to a bitmap in %TEMP%, then
            // closed. It exists so a menu change can be verified on a
            // test machine instead of by the first person who opens
            // the menu (the 2.0.4 preview-card lesson).
            if (Environment.GetEnvironmentVariable("BINGWALLPAPER_SELFTEST") == "1")
            {
                var selfTest = new System.Windows.Forms.Timer();
                selfTest.Interval = 900;
                selfTest.Tick += delegate
                {
                    selfTest.Stop();
                    try
                    {
                        menu.Show(120, 120);
                        Application.DoEvents();
                        var lines = new System.Collections.Generic.List<string>();
                        foreach (ToolStripItem it in menu.Items)
                            lines.Add(it.GetType().Name + " Size=" + it.Size + " Visible=" + it.Visible);
                        lines.Add("TitleLabel Text=" + titleLabel.Text);
                        lines.Add("CountLabel Text=" + countLabel.Text);
                        File.WriteAllLines(Path.Combine(Path.GetTempPath(), "bw-selftest.log"), lines.ToArray());
                        using (var bmp = new Bitmap(menu.Width, menu.Height))
                        {
                            menu.DrawToBitmap(bmp, new Rectangle(0, 0, menu.Width, menu.Height));
                            bmp.Save(Path.Combine(Path.GetTempPath(), "bw-selftest.png"), System.Drawing.Imaging.ImageFormat.Png);
                        }
                        menu.Close();
                    }
                    catch { }
                };
                selfTest.Start();
            }
        }

        // A second launch of the exe asks this instance (through a
        // named event the second instance signals before exiting) to
        // open its Settings window — the Windows mirror of the macOS
        // showExistingInstance notification. A waiter thread flips a
        // flag; a UI-thread timer polls it and opens the window.
        private void StartShowSettingsListener()
        {
            try
            {
                showSettingsEvent = new EventWaitHandle(false, EventResetMode.AutoReset, "BingWallpaperShowSettings");
                var thread = new Thread(delegate()
                {
                    while (true)
                    {
                        showSettingsEvent.WaitOne();
                        showSettingsRequested = true;
                    }
                });
                thread.IsBackground = true;
                thread.Start();
            }
            catch (Exception ex) { Core.Log("ShowSettings listener failed: " + ex.Message); }

            pollTimer = new System.Windows.Forms.Timer();
            pollTimer.Interval = 400;
            pollTimer.Tick += delegate
            {
                if (showSettingsRequested)
                {
                    showSettingsRequested = false;
                    ShowSettings();
                }
            };
            pollTimer.Start();
        }

        protected override void ExitThreadCore()
        {
            if (timer != null) timer.Stop();
            if (pollTimer != null) pollTimer.Stop();
            if (tray != null) { tray.Visible = false; tray.Dispose(); }
            base.ExitThreadCore();
        }

        private IndexEntry CurrentEntry()
        {
            List<IndexEntry> index = Core.LoadIndex();
            List<IndexEntry> onDisk = Core.OnDiskEntries(index);
            if (onDisk.Count == 0) return null;
            string cur = Settings.CurrentStartDate;
            IndexEntry found = Core.Find(onDisk, cur);
            return found ?? onDisk[onDisk.Count - 1];
        }

        // 2.0.6 (Fred): the title shown follows the file-name format
        // picked in Settings — English shows the en-US text, Bilingual
        // stacks the zh-CN text over the en-US text, Local shows the
        // local-market text. The format's own default already follows
        // the system language, so an untouched install shows the title
        // in the app's language. A picture whose per-market texts were
        // never captured (older than the markets' window) falls back
        // to the stored Copyright, as before.
        private static string DisplayTitle(IndexEntry e)
        {
            switch (Settings.Format)
            {
                case FileNameFormat.Bilingual:
                {
                    // Both descriptions, the credit once — the
                    // macOS menu's layout. Joining the two full
                    // strings printed the "(© ...)" credit twice,
                    // once under each language (Fred, 2026-11-30).
                    string zhDesc, zhCredit, enDesc, enCredit;
                    SplitTitle(FirstText(e.CopyrightZh, e.Copyright), out zhDesc, out zhCredit);
                    SplitTitle(FirstText(e.CopyrightEn, e.Copyright), out enDesc, out enCredit);
                    var parts = new List<string>();
                    if (!string.IsNullOrEmpty(zhDesc)) parts.Add(zhDesc);
                    if (!string.IsNullOrEmpty(enDesc) && enDesc != zhDesc) parts.Add(enDesc);
                    string credit = !string.IsNullOrEmpty(enCredit) ? enCredit : zhCredit;
                    if (!string.IsNullOrEmpty(credit)) parts.Add(credit);
                    if (parts.Count > 0) return string.Join("\n", parts.ToArray());
                    break;
                }
                case FileNameFormat.English:
                    return ComposeTitle(FirstText(e.CopyrightEn, e.Copyright));
                default: // Local
                    return ComposeTitle(FirstText(e.CopyrightLocal, e.Copyright));
            }
            return ComposeTitle(e.Copyright);
        }

        private static string FirstText(string preferred, string fallback)
        {
            return string.IsNullOrEmpty(preferred) ? fallback : preferred;
        }

        // One market's title as the menu shows it: the description,
        // then the credit on its own line without its parentheses —
        // the macOS menu's two rows, in a single label.
        private static string ComposeTitle(string full)
        {
            string desc, credit;
            SplitTitle(full, out desc, out credit);
            if (string.IsNullOrEmpty(desc)) return full;
            return string.IsNullOrEmpty(credit) ? desc : desc + "\n" + credit;
        }

        // Split a full Bing copyright string at its first "(":
        // everything before it is the description; the rest is the
        // credit, with the wrapping parentheses stripped.
        private static void SplitTitle(string full, out string desc, out string credit)
        {
            desc = (full ?? "").Trim();
            credit = "";
            int paren = desc.IndexOf('(');
            if (paren >= 0)
            {
                credit = desc.Substring(paren).Trim().Trim('(', ')').Trim();
                desc = desc.Substring(0, paren).Trim();
            }
        }

        // Refresh the menu header: the preview card shows the current
        // picture, the text line under it carries the picture's full
        // description + copyright (the macOS menu's second row), and
        // the tray tooltip keeps naming the current picture.
        private void RefreshTitle()
        {
            IndexEntry cur = CurrentEntry();
            if (cur == null)
            {
                titleLabel.Text = L.NO_IMAGE;
                card.SetImage(null);
            }
            else
            {
                string displayTitle = DisplayTitle(cur);
                titleLabel.Text = !string.IsNullOrEmpty(displayTitle) ? displayTitle : (cur.Title ?? cur.StartDate);
                card.SetImage(Path.Combine(Core.SaveDir, cur.FileName));
                string head = Core.Keywords(displayTitle ?? "");
                string tip = string.IsNullOrEmpty(head) ? (cur.Title ?? cur.StartDate) : head.Replace('_', ' ');
                string trayText = "BingWallpaper - " + tip;
                if (trayText.Length >= 64) trayText = trayText.Substring(0, 63);
                tray.Text = trayText;
            }
            UpdateNavState();
        }

        // Startup wallpaper, mirroring the macOS showNewestImage: with
        // Stick on and the pinned picture still on disk, the pinned
        // picture goes back up; otherwise the newest picture — the
        // browsing position is not kept across restarts.
        private void EnsureWallpaperCurrent()
        {
            List<IndexEntry> index = Core.LoadIndex();
            List<IndexEntry> onDisk = Core.OnDiskEntries(index);
            if (onDisk.Count == 0) return;
            IndexEntry target = null;
            if (Settings.StickEnabled)
            {
                target = Core.Find(onDisk, Settings.CurrentStartDate);
            }
            if (target == null) target = onDisk[onDisk.Count - 1];
            Core.SetWallpaper(Path.Combine(Core.SaveDir, target.FileName));
            Settings.CurrentStartDate = target.StartDate;
        }

        private void OpenPhotoFolder()
        {
            try
            {
                if (!Directory.Exists(Core.SaveDir)) Directory.CreateDirectory(Core.SaveDir);
                System.Diagnostics.Process.Start("explorer.exe", "\"" + Core.SaveDir + "\"");
            }
            catch (Exception ex) { Core.Log("OpenPhotoFolder failed: " + ex.Message); }
        }

        private void OpenCopyrightLink()
        {
            IndexEntry cur = CurrentEntry();
            if (cur != null && !string.IsNullOrEmpty(cur.CopyrightLink))
            {
                try { System.Diagnostics.Process.Start(cur.CopyrightLink); }
                catch (Exception ex) { Core.Log("OpenCopyrightLink failed: " + ex.Message); }
            }
        }

        // Browsing away from the pinned picture releases the pin: a
        // Previous / Next / Today click means "show me another day",
        // so Stick turns itself off and the wallpaper and the title
        // follow the click. (The incoherent state — state moved, pin
        // still on, wallpaper unmoved — is what must never happen.)
        private void ReleaseStickForBrowsing()
        {
            if (Settings.StickEnabled)
            {
                Settings.StickEnabled = false;
                stickItem.Checked = false;
            }
        }

        // Navigation controls grey out at the archive boundaries: no
        // older picture -> the card's left arrow disabled; already on
        // the newest picture -> right arrow and Today disabled.
        // Recomputed every time the menu opens, so it tracks
        // refreshes too. The "X / Y" position line under the preview
        // card reads this very same computation: the on-disk list is
        // sorted oldest first, so X = pos + 1 (today's picture is
        // number Y) and Y = onDisk.Count.
        private void UpdateNavState()
        {
            List<IndexEntry> index = Core.LoadIndex();
            List<IndexEntry> onDisk = Core.OnDiskEntries(index);
            if (onDisk.Count == 0)
            {
                card.PrevButton.Enabled = false;
                card.NextButton.Enabled = false;
                todayItem.Enabled = false;
                countHost.Visible = false;
                return;
            }
            int pos = onDisk.Count - 1;
            string cur = Settings.CurrentStartDate;
            for (int i = 0; i < onDisk.Count; i++)
                if (onDisk[i].StartDate == cur) { pos = i; break; }
            card.PrevButton.Enabled = pos > 0;
            card.NextButton.Enabled = pos < onDisk.Count - 1;
            todayItem.Enabled = pos < onDisk.Count - 1;
            countHost.Visible = true;
            countLabel.Text = string.Format(CultureInfo.InvariantCulture, "{0} / {1}", pos + 1, onDisk.Count);
        }

        private void StepDay(int delta)
        {
            ReleaseStickForBrowsing();
            List<IndexEntry> index = Core.LoadIndex();
            List<IndexEntry> onDisk = Core.OnDiskEntries(index);
            if (onDisk.Count == 0) return;
            int pos = onDisk.Count - 1;
            string cur = Settings.CurrentStartDate;
            for (int i = 0; i < onDisk.Count; i++)
                if (onDisk[i].StartDate == cur) { pos = i; break; }
            int next = pos + delta;
            if (next < 0 || next >= onDisk.Count) return;
            IndexEntry target = onDisk[next];
            Core.SetWallpaper(Path.Combine(Core.SaveDir, target.FileName));
            Settings.CurrentStartDate = target.StartDate;
            RefreshTitle();
        }

        private void JumpToToday()
        {
            ReleaseStickForBrowsing();
            List<IndexEntry> index = Core.LoadIndex();
            List<IndexEntry> onDisk = Core.OnDiskEntries(index);
            if (onDisk.Count == 0) return;
            IndexEntry newest = onDisk[onDisk.Count - 1];
            Core.SetWallpaper(Path.Combine(Core.SaveDir, newest.FileName));
            Settings.CurrentStartDate = newest.StartDate;
            RefreshTitle();
        }

        private void ToggleStick()
        {
            bool on = !Settings.StickEnabled;
            Settings.StickEnabled = on;
            stickItem.Checked = on;
            if (!on)
            {
                // Stick released: today's picture goes up right away.
                JumpToToday();
            }
            // Pinning changes no position, but keep the count line
            // recomputed on every state change, like the nav buttons.
            UpdateNavState();
        }

        private async Task SilentUpdate()
        {
            if (updating) return;
            updating = true;
            try
            {
                UpdateOutcome outcome = await Core.Update();
                // Background refreshes stay completely silent, like
                // macOS: no balloons, no popups — the new picture (or
                // the quietly grown archive, while Stick is on) is
                // simply there the next time the user looks.
                if (outcome == UpdateOutcome.Updated)
                {
                    RefreshTitle();
                }
            }
            catch (Exception ex) { Core.Log("SilentUpdate failed: " + ex.Message); }
            finally { updating = false; }
        }

        private async Task RefreshWithFeedback()
        {
            if (updating) return;
            updating = true;
            refreshItem.Enabled = false;
            try
            {
                UpdateOutcome outcome = await Core.Update();
                RefreshTitle();
                string message;
                if (outcome == UpdateOutcome.Updated) message = L.REFRESH_OK;
                else if (outcome == UpdateOutcome.UpToDate) message = L.REFRESH_UPTODATE;
                else message = L.REFRESH_FAIL;
                MessageBox.Show(message, "BingWallpaper",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            catch (Exception ex)
            {
                Core.Log("Refresh failed: " + ex.Message);
                MessageBox.Show(L.REFRESH_FAIL, "BingWallpaper",
                    MessageBoxButtons.OK, MessageBoxIcon.Information);
            }
            finally
            {
                updating = false;
                refreshItem.Enabled = true;
            }
        }

        private async Task CheckForUpdates(bool interactive)
        {
            if (checkingUpdate) return;
            checkingUpdate = true;
            try
            {
                ReleaseInfo rel = await AppUpdate.FetchLatest();
                if (rel == null)
                {
                    if (interactive)
                        MessageBox.Show(L.CHECKFAIL_BODY, L.CHECKFAIL_TITLE, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                Settings.LastAppCheck = DateTime.Now;
                Version cur = AppUpdate.CurrentVersion;
                if (rel.Version > cur)
                {
                    pendingUpdate = rel;
                    // Manual and silent checks alike surface the one
                    // dialog the macOS app shows, with its wording.
                    bool wantsUpdate;
                    using (var prompt = new UpdatePromptForm(cur, rel))
                    {
                        wantsUpdate = prompt.ShowDialog() == DialogResult.OK;
                    }
                    if (wantsUpdate)
                    {
                        await InstallUpdate();
                    }
                }
                else if (interactive)
                {
                    MessageBox.Show(L.UPTODATE_BODY, L.UPTODATE_TITLE, MessageBoxButtons.OK, MessageBoxIcon.Information);
                }
            }
            catch (Exception ex) { Core.Log("CheckForUpdates failed: " + ex.Message); }
            finally { checkingUpdate = false; }
        }

        private async Task InstallUpdate()
        {
            if (pendingUpdate == null) return;
            updateItem.Enabled = false;
            try
            {
                string staged = await AppUpdate.Stage(pendingUpdate);
                if (staged == null)
                {
                    MessageBox.Show(L.DLFAIL_BODY, L.DLFAIL_TITLE, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
                if (AppUpdate.SwapAndRelaunch(staged))
                {
                    ExitThread();
                }
                else
                {
                    MessageBox.Show(L.INSTALL_FAIL, L.INSTALL_FAIL_TITLE, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                }
            }
            catch (Exception ex) { Core.Log("InstallUpdate failed: " + ex.Message); }
            finally { updateItem.Enabled = true; }
        }

        // After a UI-language switch in Settings: the string table
        // has been reloaded, so re-text every menu item in place —
        // the switch lands without a restart (NASA-APOD 2.1.0 rule).
        private void RetextMenu()
        {
            stickItem.Text = L.STICK;
            openItem.Text = L.OPEN_FOLDER;
            refreshItem.Text = L.REFRESH;
            todayItem.Text = L.TODAY;
            settingsItem.Text = L.SETTINGS;
            updateItem.Text = L.CHECK_UPDATES;
            aboutItem.Text = L.ABOUT_MENU;
            quitItem.Text = L.QUIT;
            RefreshTitle();
        }

        private void ShowSettings()
        {
            if (settingsOpen) return;
            settingsOpen = true;
            try
            {
                using (var form = new SettingsForm())
                {
                    form.LanguageChanged += delegate { RetextMenu(); };
                    // Reset Database refills the archive right away,
                    // like the macOS button does. Any update already
                    // running is waited out first so the refill is not
                    // skipped by SilentUpdate's re-entry guard; the
                    // form's Reset button stays greyed until it is done.
                    form.ResetRequested += async delegate
                    {
                        try
                        {
                            for (int i = 0; i < 240 && updating; i++) await Task.Delay(500);
                            await SilentUpdate();
                        }
                        catch (Exception ex) { Core.Log("Reset refill failed: " + ex.Message); }
                        form.CompleteReset();
                    };
                    form.ShowDialog();
                }
            }
            finally { settingsOpen = false; }
        }
    }

    // ------------------------------------------------------------------
    // Settings form — mirrors the macOS Settings window: every change
    // takes effect immediately (no OK/Cancel), the window title names
    // the app and its version, the photo folder is chosen through a
    // path button, and a Reset Database button clears the archive's
    // older records and refills it.
    // ------------------------------------------------------------------

    class SettingsForm : Form
    {
        // Raised after a successful Reset Database; the tray app runs
        // an update so the archive refills right away (macOS parity).
        public event Action ResetRequested;

        // Raised when the UI language changes; the tray app re-texts
        // its menu so the switch lands without a restart.
        public event Action LanguageChanged;

        // Called by the tray app when the reset's refill update has
        // finished: the Reset button becomes usable again.
        public void CompleteReset()
        {
            if (IsDisposed) return;
            btnReset.Enabled = true;
        }

        private RadioButton rbEnglish;
        private RadioButton rbBilingual;
        private RadioButton rbLocal;
        private ComboBox cbKeep;
        private CheckBox ckLogin;
        private CheckBox ckUpdate;
        private Button btnPath;
        private Button btnReset;
        private ComboBox cbLang;
        private Label lblFormat;
        private Label lblKeep;
        private Label lblPhotos;
        private Label lblLang;
        private Button btnClose;
        private bool loading;

        public SettingsForm()
        {
            Text = string.Format(L.SET_TITLE_FMT, Assembly.GetExecutingAssembly().GetName().Version.ToString(3));
            try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            MinimizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            Width = 430;
            Height = 422;
            Font = L.UIFont(9f);

            lblFormat = new Label();
            lblFormat.Text = L.FMT_LABEL;
            lblFormat.Left = 16; lblFormat.Top = 16; lblFormat.Width = 380;
            Controls.Add(lblFormat);

            rbEnglish = new RadioButton();
            rbEnglish.Text = L.FMT_ENGLISH + " — Bing_2026-11-24_Fiddlehead_fern.jpg";
            rbEnglish.Left = 32; rbEnglish.Top = 42; rbEnglish.Width = 380;
            rbEnglish.CheckedChanged += delegate { if (!loading && rbEnglish.Checked) Settings.Format = FileNameFormat.English; };
            Controls.Add(rbEnglish);

            rbBilingual = new RadioButton();
            rbBilingual.Text = L.FMT_BILINGUAL + " — Bing_2026-11-24_蕨菜-Fiddlehead_fern.jpg";
            rbBilingual.Left = 32; rbBilingual.Top = 66; rbBilingual.Width = 380;
            rbBilingual.CheckedChanged += delegate { if (!loading && rbBilingual.Checked) Settings.Format = FileNameFormat.Bilingual; };
            Controls.Add(rbBilingual);

            rbLocal = new RadioButton();
            rbLocal.Text = L.FMT_LOCAL;
            rbLocal.Left = 32; rbLocal.Top = 90; rbLocal.Width = 380;
            rbLocal.CheckedChanged += delegate { if (!loading && rbLocal.Checked) Settings.Format = FileNameFormat.Local; };
            Controls.Add(rbLocal);

            lblKeep = new Label();
            lblKeep.Text = L.KEEP_LABEL;
            lblKeep.Left = 16; lblKeep.Top = 126; lblKeep.Width = 140;
            Controls.Add(lblKeep);

            cbKeep = new ComboBox();
            cbKeep.DropDownStyle = ComboBoxStyle.DropDownList;
            cbKeep.Left = 160; cbKeep.Top = 122; cbKeep.Width = 120;
            cbKeep.Items.Add(string.Format(L.KEEP_DAYS_FMT, 5));
            cbKeep.Items.Add(string.Format(L.KEEP_DAYS_FMT, 10));
            cbKeep.Items.Add(string.Format(L.KEEP_DAYS_FMT, 50));
            cbKeep.Items.Add(string.Format(L.KEEP_DAYS_FMT, 100));
            cbKeep.Items.Add(L.KEEP_FOREVER);
            cbKeep.SelectedIndexChanged += delegate
            {
                if (loading) return;
                int[] days = new int[] { 5, 10, 50, 100, 0 };
                Settings.KeepDays = days[Math.Max(0, cbKeep.SelectedIndex)];
            };
            Controls.Add(cbKeep);

            ckLogin = new CheckBox();
            ckLogin.Text = L.LAUNCH_LOGIN;
            ckLogin.Left = 16; ckLogin.Top = 160; ckLogin.Width = 380;
            ckLogin.CheckedChanged += delegate { if (!loading) Settings.LaunchAtLogin = ckLogin.Checked; };
            Controls.Add(ckLogin);

            ckUpdate = new CheckBox();
            ckUpdate.Text = L.AUTOUPDATE_TXT;
            ckUpdate.Left = 16; ckUpdate.Top = 186; ckUpdate.Width = 380;
            ckUpdate.CheckedChanged += delegate { if (!loading) Settings.AutoUpdateCheck = ckUpdate.Checked; };
            Controls.Add(ckUpdate);

            lblPhotos = new Label();
            lblPhotos.Text = L.PHOTOS_LABEL;
            lblPhotos.Left = 16; lblPhotos.Top = 220; lblPhotos.Width = 380;
            Controls.Add(lblPhotos);

            // The path itself is the button, like macOS: clicking it
            // opens the folder picker and the choice applies at once.
            // The old folder's archive is left untouched; new downloads
            // go to the new folder from the next update on.
            btnPath = new Button();
            btnPath.Text = Core.SaveDir;
            btnPath.TextAlign = ContentAlignment.MiddleLeft;
            btnPath.Left = 16; btnPath.Top = 244; btnPath.Width = 388; btnPath.Height = 28;
            btnPath.Click += delegate
            {
                using (var dlg = new FolderBrowserDialog())
                {
                    dlg.SelectedPath = Core.SaveDir;
                    if (dlg.ShowDialog() == DialogResult.OK)
                    {
                        Settings.SaveDirPath = dlg.SelectedPath;
                        btnPath.Text = Core.SaveDir;
                    }
                }
            };
            Controls.Add(btnPath);

            lblLang = new Label();
            lblLang.Text = L.UI_LANG_LABEL;
            lblLang.Left = 16; lblLang.Top = 292; lblLang.Width = 140;
            Controls.Add(lblLang);

            cbLang = new ComboBox();
            cbLang.DropDownStyle = ComboBoxStyle.DropDownList;
            cbLang.Left = 160; cbLang.Top = 288; cbLang.Width = 140;
            cbLang.Items.Add(L.UI_LANG_SYSTEM);
            cbLang.Items.Add("简体中文");
            cbLang.Items.Add("English");
            cbLang.SelectedIndexChanged += delegate
            {
                if (loading) return;
                string[] codes = new string[] { "", "zh-Hans", "en" };
                Settings.UILanguage = codes[Math.Max(0, cbLang.SelectedIndex)];
                L.ReloadLanguage();
                RetextForm();
                if (LanguageChanged != null) LanguageChanged();
            };
            Controls.Add(cbLang);

            btnReset = new Button();
            btnReset.Text = L.RESET_DB;
            btnReset.Left = 16; btnReset.Top = 328; btnReset.Width = 140; btnReset.Height = 28;
            btnReset.Click += delegate
            {
                // Grey the button out while the reset (and the refill
                // update it triggers) runs; the tray app calls
                // CompleteReset() when everything is done. No success
                // dialog by design; failures still show a warning.
                btnReset.Enabled = false;
                if (Core.ResetDatabase())
                {
                    if (ResetRequested != null) ResetRequested();
                    else btnReset.Enabled = true;
                }
                else
                {
                    MessageBox.Show(L.RESET_FAIL, "BingWallpaper", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    btnReset.Enabled = true;
                }
            };
            Controls.Add(btnReset);

            btnClose = new Button();
            btnClose.Text = L.CLOSE;
            btnClose.Left = 324; btnClose.Top = 328; btnClose.Width = 80; btnClose.Height = 28;
            btnClose.DialogResult = DialogResult.Cancel;
            Controls.Add(btnClose);
            CancelButton = btnClose;

            LoadValues();
        }

        private void LoadValues()
        {
            loading = true;
            try
            {
                FileNameFormat f = Settings.Format;
                rbEnglish.Checked = f == FileNameFormat.English;
                rbBilingual.Checked = f == FileNameFormat.Bilingual;
                rbLocal.Checked = f == FileNameFormat.Local;
                int keep = Settings.KeepDays;
                cbKeep.SelectedIndex = keep == 5 ? 0 : keep == 10 ? 1 : keep == 100 ? 3 : keep == 0 ? 4 : 2;
                ckLogin.Checked = Settings.LaunchAtLogin;
                ckUpdate.Checked = Settings.AutoUpdateCheck;
                string ui = Settings.UILanguage;
                cbLang.SelectedIndex = ui == "zh-Hans" ? 1 : ui == "en" ? 2 : 0;
            }
            finally { loading = false; }
        }

        // Re-text the whole form after a UI-language switch: every
        // label follows the new language at once, in the window the
        // user is already looking at — no close-and-reopen detour.
        private void RetextForm()
        {
            Text = string.Format(L.SET_TITLE_FMT, Assembly.GetExecutingAssembly().GetName().Version.ToString(3));
            Font = L.UIFont(9f);
            lblFormat.Text = L.FMT_LABEL;
            rbEnglish.Text = L.FMT_ENGLISH + " — Bing_2026-11-24_Fiddlehead_fern.jpg";
            rbBilingual.Text = L.FMT_BILINGUAL + " — Bing_2026-11-24_蕨菜-Fiddlehead_fern.jpg";
            rbLocal.Text = L.FMT_LOCAL;
            lblKeep.Text = L.KEEP_LABEL;
            int keepSel = cbKeep.SelectedIndex;
            loading = true;
            try
            {
                cbKeep.Items.Clear();
                cbKeep.Items.Add(string.Format(L.KEEP_DAYS_FMT, 5));
                cbKeep.Items.Add(string.Format(L.KEEP_DAYS_FMT, 10));
                cbKeep.Items.Add(string.Format(L.KEEP_DAYS_FMT, 50));
                cbKeep.Items.Add(string.Format(L.KEEP_DAYS_FMT, 100));
                cbKeep.Items.Add(L.KEEP_FOREVER);
                cbKeep.SelectedIndex = keepSel;
                cbLang.Items[0] = L.UI_LANG_SYSTEM;
            }
            finally { loading = false; }
            ckLogin.Text = L.LAUNCH_LOGIN;
            ckUpdate.Text = L.AUTOUPDATE_TXT;
            lblPhotos.Text = L.PHOTOS_LABEL;
            lblLang.Text = L.UI_LANG_LABEL;
            btnReset.Text = L.RESET_DB;
            btnClose.Text = L.CLOSE;
        }
    }

    // ------------------------------------------------------------------
    // Entry point
    // ------------------------------------------------------------------

    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            // A bare csc-built exe gets legacy TLS defaults (strong
            // crypto off); Bing's endpoints tolerate that, GitHub's do
            // not — the 1.0.6 update check died on the handshake
            // ("Could not create SSL/TLS secure channel", verified by
            // A/B probe 2026-11-24). Opt into strong crypto and
            // TLS 1.2 before the networking stack wakes up. The
            // shipped BingWallpaper.exe.config declares the same.
            try { AppContext.SetSwitch("Switch.System.Net.DontEnableSchUseStrongCrypto", false); }
            catch { }
            try { ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12 | SecurityProtocolType.Tls11; }
            catch { }

            bool selftest = false;
            bool updated = false;
            foreach (string a in args)
            {
                if (a == "--selftest") selftest = true;
                if (a == "--updated") updated = true;
            }

            if (selftest) return RunSelfTest();

            // After a self-update swap the previous instance may still
            // be exiting: wait for its mutex instead of giving up.
            bool createdNew = false;
            Mutex mutex = null;
            int attempts = updated ? 50 : 1;
            for (int i = 0; i < attempts && !createdNew; i++)
            {
                if (i > 0) Thread.Sleep(200);
                mutex = new Mutex(true, "BingWallpaperForWindows", out createdNew);
                if (!createdNew) { mutex.Dispose(); mutex = null; }
            }
            if (!createdNew)
            {
                // Already running: ask the running instance to open its
                // Settings window (the macOS showExistingInstance
                // behaviour) instead of exiting without a trace.
                try
                {
                    using (EventWaitHandle evt = EventWaitHandle.OpenExisting("BingWallpaperShowSettings"))
                    {
                        evt.Set();
                    }
                }
                catch { }
                return 0;
            }

            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            Application.Run(new TrayApp());
            GC.KeepAlive(mutex);
            return 0;
        }

        // Headless verification: one update cycle, results written to
        // selftest.txt in the state dir; exit code 0 unless it failed.
        private static int RunSelfTest()
        {
            var lines = new List<string>();
            int code = 0;
            try
            {
                lines.Add("SaveDir=" + Core.SaveDir);
                lines.Add("UICulture=" + CultureInfo.CurrentUICulture.Name);
                lines.Add("Lang=" + (L.Zh ? "zh" : "en"));
                lines.Add("Sample=" + L.STICK + " | " + L.SETTINGS + " | " + L.KEEP_FOREVER + " | " + L.QUIT);
                UpdateOutcome outcome = Core.Update().GetAwaiter().GetResult();
                lines.Add("Outcome=" + outcome.ToString());
                List<IndexEntry> index = Core.LoadIndex();
                List<IndexEntry> onDisk = Core.OnDiskEntries(index);
                lines.Add("OnDisk=" + onDisk.Count.ToString(CultureInfo.InvariantCulture));
                foreach (IndexEntry e in onDisk)
                    lines.Add("  " + e.StartDate + " -> " + e.FileName);
                lines.Add("CurrentStartDate=" + Settings.CurrentStartDate);
                if (outcome == UpdateOutcome.Failed) code = 2;
            }
            catch (Exception ex)
            {
                lines.Add("EXCEPTION " + ex.GetType().Name + ": " + ex.Message);
                code = 3;
            }
            try { File.WriteAllLines(Path.Combine(Core.StateDir, "selftest.txt"), lines.ToArray()); }
            catch { }
            return code;
        }
    }
}
