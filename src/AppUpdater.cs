using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace DeskWidgets
{
    static class AppUpdater
    {
        internal const string AppVersion = "1.10.3";
        const string RepoOwner = "whoissaaif";
        const string RepoName = "desk-widgets";
        const string ApiUrl = "https://api.github.com/repos/" + RepoOwner + "/" + RepoName + "/releases/latest";
        const string ExeName = "DeskWidgets.exe";
        const string SetupName = "DeskWidgets-Setup.exe";

        static string foundVersion, foundNotes, foundUrl, foundSetupUrl;

        // Set by Main for --update-failed, which the batch in SwapExe passes when the new exe did
        // not land. Without it a denied copy was indistinguishable from a successful update.
        internal static bool SwapFailed;

        internal static void ReportSwapFailed()
        {
            AlertDialog.Show("Update Failed", "The download couldn't replace the installed copy, " +
                "so this is still version " + AppVersion + ".\n\nInstalling the new " +
                "version from the website updates it.");
        }

        public static void CheckInBackground()
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                // No network, or a name that does not resolve yet because the PC has only just
                // started: there is no update to report and nothing to do about it. The catch is
                // what makes that harmless -- an exception let out of a pool thread takes the whole
                // app down, so a check that found no network crashed the app a few seconds after
                // launch, and only on the runs where the network was not up yet.
                try
                {
                    if (!FindUpdate()) return;
                    string ver = foundVersion, notes = foundNotes, url = foundUrl, setup = foundSetupUrl;
                    App.RunOnUi(delegate { ShowUpdateDialog(ver, notes, url, setup); });
                }
                catch (Exception) { } // tried again at the next launch
            });
        }

        public static void CheckManual(Action<bool> onComplete)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                bool found = false;
                try { found = FindUpdate(); }
                catch (Exception) { }
                App.RunOnUi(delegate { onComplete(found); });
            });
        }

        public static void PromptInstall()
        {
            if (foundVersion == null || foundUrl == null) return;
            ShowUpdateDialog(foundVersion, foundNotes ?? "", foundUrl, foundSetupUrl);
        }

        static bool FindUpdate()
        {
            // The Store updates a packaged build, and an MSIX install folder is read-only, so the
            // swap below could not work even if policy allowed it. One gate: every entry point
            // reaches here, and PromptInstall has nothing cached without it.
            if (App.IsPackaged) return false;

            string json = Http.Get(ApiUrl);
            var jss = new System.Web.Script.Serialization.JavaScriptSerializer();
            var obj = jss.DeserializeObject(json) as Dictionary<string, object>;
            if (obj == null) return false;

            object tagObj;
            if (!obj.TryGetValue("tag_name", out tagObj)) return false;
            string tag = tagObj as string;
            if (tag == null) return false;
            if (tag.StartsWith("v", StringComparison.OrdinalIgnoreCase)) tag = tag.Substring(1);

            Version remote;
            Version current;
            if (!Version.TryParse(tag, out remote)) return false;
            if (!Version.TryParse(AppVersion, out current)) return false;
            if (remote <= current) return false;

            string downloadUrl = null, setupUrl = null;
            object assetsObj;
            if (obj.TryGetValue("assets", out assetsObj))
            {
                var assets = assetsObj as object[];
                if (assets != null)
                {
                    foreach (object a in assets)
                    {
                        var asset = a as Dictionary<string, object>;
                        if (asset == null) continue;
                        object nameObj, urlObj;
                        if (!asset.TryGetValue("name", out nameObj)) continue;
                        if (!asset.TryGetValue("browser_download_url", out urlObj)) continue;
                        string name = nameObj as string, url = urlObj as string;
                        if (string.Equals(name, ExeName, StringComparison.OrdinalIgnoreCase)) downloadUrl = url;
                        else if (string.Equals(name, SetupName, StringComparison.OrdinalIgnoreCase)) setupUrl = url;
                    }
                }
            }

            if (downloadUrl == null) downloadUrl = LatestAssetUrl(ExeName);
            if (setupUrl == null) setupUrl = LatestAssetUrl(SetupName);

            string releaseNotes = "";
            object bodyObj;
            if (obj.TryGetValue("body", out bodyObj) && bodyObj is string)
            {
                releaseNotes = ((string)bodyObj).Trim();
                if (releaseNotes.Length > 300)
                    releaseNotes = releaseNotes.Substring(0, 297) + "...";
            }

            foundVersion = tag;
            foundNotes = releaseNotes;
            foundUrl = downloadUrl;
            foundSetupUrl = setupUrl;
            return true;
        }

        static string LatestAssetUrl(string name)
        {
            return "https://github.com/" + RepoOwner + "/" + RepoName + "/releases/latest/download/" + name;
        }

        static void ShowUpdateDialog(string version, string notes, string downloadUrl, string setupUrl)
        {
            string message = "A newer version of Desk Widgets is ready to install.";
            if (notes.Length > 0) message += "\n\n" + notes;

            var facts = new[]
            {
                new KeyValuePair<string, string>("Installed", AppVersion),
                new KeyValuePair<string, string>("Latest", version)
            };

            bool install = AlertDialog.ConfirmUpdate("An Update Is Available", message, facts);
            if (install) DownloadAndInstall(downloadUrl, setupUrl);
        }

        // An all-users install lives under Program Files, which the person running the app cannot
        // write to. The exe swap below used to be the only path: its copy was denied, the batch
        // relaunched the same exe, and the app offered the same update again at every launch with
        // nothing to show that anything had failed. Where the exe cannot be replaced in place --
        // and wherever the installer put this copy, so the version in Programs and Features keeps
        // up and files other than the exe are updated too -- run the installer instead. It asks
        // for elevation itself, and closes the running copy (CloseApplications in installer.iss).
        static bool PreferSetup()
        {
            return InstalledBySetup() || !CanReplaceExeInPlace();
        }

        static bool InstalledBySetup()
        {
            try { return File.Exists(Path.Combine(InstallDir(), "unins000.exe")); }
            catch (Exception) { return false; }
        }

        static bool CanReplaceExeInPlace()
        {
            try
            {
                string probe = Path.Combine(InstallDir(), "update-probe.tmp");
                using (new FileStream(probe, FileMode.Create, FileAccess.Write, FileShare.None)) { }
                File.Delete(probe);
                return true;
            }
            catch (Exception) { return false; }
        }

        static string InstallDir()
        {
            return Path.GetDirectoryName(Application.ExecutablePath);
        }

        static void DownloadAndInstall(string url, string setupUrl)
        {
            if (setupUrl != null && PreferSetup()) RunSetup(setupUrl);
            else SwapExe(url);
        }

        static void RunSetup(string url)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string setup = Path.Combine(Path.GetTempPath(), "DeskWidgets-Setup-update.exe");
                    File.WriteAllBytes(setup, Http.GetBytes(url));
                    App.RunOnUi(delegate
                    {
                        try
                        {
                            // Silent: a progress window, no wizard pages. Inno reuses the privileges
                            // the previous install was made with (UsePreviousPrivileges), so an
                            // all-users install stays one instead of becoming a second per-user copy.
                            Process.Start(new ProcessStartInfo(setup, "/SILENT /NORESTART")
                            {
                                UseShellExecute = true
                            });
                            Application.Exit();
                        }
                        catch (Exception ex) { ReportFailed(ex); }
                    });
                }
                catch (Exception ex)
                {
                    App.RunOnUi(delegate { ReportFailed(ex); });
                }
            });
        }

        static void ReportFailed(Exception ex)
        {
            AlertDialog.Show("Update Failed", "The update couldn't be installed: " + ex.Message +
                "\n\nYou can download it manually from the website.");
        }

        static void SwapExe(string url)
        {
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    string tempExe = Path.Combine(Path.GetTempPath(), "DeskWidgets_update.exe");
                    byte[] data = Http.GetBytes(url);
                    File.WriteAllBytes(tempExe, data);

                    string target = Application.ExecutablePath;
                    string bat = Path.Combine(Path.GetTempPath(), "deskwidgets_update.bat");
                    File.WriteAllText(bat,
                        "@echo off\r\n" +
                        "timeout /t 2 /nobreak >nul\r\n" +
                        "copy /y \"" + tempExe + "\" \"" + target + "\"\r\n" +
                        // copy does not report a denied write through errorlevel reliably, so the
                        // file itself is the test. Without it a failed swap relaunched the old exe
                        // and looked exactly like a successful update.
                        "fc /b \"" + tempExe + "\" \"" + target + "\" >nul\r\n" +
                        "if errorlevel 1 (start \"\" \"" + target + "\" --update-failed)" +
                        " else (start \"\" \"" + target + "\")\r\n" +
                        "del \"" + tempExe + "\"\r\n" +
                        // Last, so deleting the running batch cannot cut a later line short.
                        "del \"%~f0\"\r\n",
                        Encoding.ASCII);

                    App.RunOnUi(delegate
                    {
                        Process.Start(new ProcessStartInfo(bat)
                        {
                            CreateNoWindow = true,
                            UseShellExecute = false,
                            WindowStyle = ProcessWindowStyle.Hidden
                        });
                        Application.Exit();
                    });
                }
                catch (Exception ex)
                {
                    App.RunOnUi(delegate { ReportFailed(ex); });
                }
            });
        }
    }
}
