using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using LodStudio.Cli.UiAudit;
using LodStudio.Engine;
using LodStudio.Services;

namespace LodStudio.Cli
{
    /// <summary>Renders the studio pages offscreen and reports layout issues for each capture.</summary>
    public static class PagesPreviewRunner
    {
        private static readonly (string Name, ThemeKind Theme, bool Compact)[] Captures =
        {
            ("page0_workbench_dark",         ThemeKind.Dark,  false),
            ("page0_workbench_light",        ThemeKind.Light, false),
            ("page0_workbench_compact_dark", ThemeKind.Dark,  true),
            ("page0_workbench_compact_light", ThemeKind.Light, true)
        };

        public static int Run(CommandLine cli)
        {
            const string legacySettingsEnvVar = "L4D2LOD_SETTINGS_DIR";
            string originalSettingsDir = Environment.GetEnvironmentVariable(AppInfo.SettingsDirEnvVar);
            string originalLegacyDir = Environment.GetEnvironmentVariable(legacySettingsEnvVar);
            bool originalAmbientSuppression = UiMotion.SuppressContinuousAmbient;
            var log = new List<string>();
            string outDir = null;
            Application app = null;
            int images = 0, layoutIssues = 0, failures = 0;

            try
            {
                outDir = Path.GetFullPath(string.IsNullOrEmpty(cli.OutDir)
                    ? Path.Combine(AppInfo.TempRoot, "pages-preview")
                    : cli.OutDir);
                string settingsDir = Path.Combine(outDir, "_settings");
                Directory.CreateDirectory(settingsDir);
                Environment.SetEnvironmentVariable(AppInfo.SettingsDirEnvVar, settingsDir);
                Environment.SetEnvironmentVariable(legacySettingsEnvVar, settingsDir);
                UiMotion.SuppressContinuousAmbient = true;

                var seed = new AppSettings
                {
                    NekomdlPath = Nekomdl.Find(null) ?? "",
                    ThemeMode = 1,
                    GenerateShadowLod = true,
                    NoFacial = true,
                    CollapseBones = "ValveBiped.Bip01_L_Hand|ValveBiped.Bip01_R_Hand",
                    SkipMainModel = true,
                    BackupEnabled = true,
                    BackupLocation = 2,
                    ReportLocation = 2,
                    AdaptiveTriangleBudget = true,
                    PrismAccent = 0,
                    MotionTier = 3
                };
                SettingsStore.Save(seed);
                if (!File.Exists(SettingsStore.FilePath))
                    throw new IOException("Could not save preview settings to " + SettingsStore.FilePath);

                app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                ThemeService.Initialize(ThemeKind.Dark);
                using (var session = ShellAuditSession.Create(outDir))
                {
                    if (File.Exists(seed.NekomdlPath))
                    {
                        var vm = session.Vm;
                        vm.TestSetEnvStrings(vm.ReductionText, vm.ReductionTone, "已设置", "Ok",
                            vm.PermissionText, vm.PermissionTone);
                    }
                    session.AddMixedTasks();
                    foreach (var capture in Captures)
                    {
                        try
                        {
                            double width = capture.Compact ? 960 : ShellAuditSession.DefaultWidth;
                            double height = capture.Compact ? 550 : ShellAuditSession.DefaultHeight;
                            session.SetSize(width, height);
                            session.Vm.Settings.ThemeMode = capture.Theme == ThemeKind.Dark ? 1 : 0;
                            if (ThemeService.Current != capture.Theme) session.SetTheme(capture.Theme);
                            UiPump.Frames(2);

                            LayoutAuditResult audit = LayoutAuditor.Audit(session.Root, capture.Name);
                            layoutIssues += audit.Overlaps + audit.OutOfBounds;
                            log.Add($"{capture.Name}: {audit.Overlaps} overlap(s), {audit.OutOfBounds} out-of-bounds");
                            log.AddRange(audit.OverlapDetails);
                            log.AddRange(audit.OutOfBoundsDetails);

                            if (Math.Round(session.Win.ActualWidth) != width || Math.Round(session.Win.ActualHeight) != height)
                                throw new InvalidOperationException($"Expected {width}×{height}, got {session.Win.ActualWidth}×{session.Win.ActualHeight}");
                            string path = Path.Combine(outDir, capture.Name + ".png");
                            session.Capture(path);
                            if (new FileInfo(path).Length == 0)
                                throw new IOException("The PNG is empty.");
                            images++;
                            if (capture.Compact) VerifyCompactNav(session);
                        }
                        catch (Exception ex)
                        {
                            failures++;
                            log.Add($"[FAIL] {capture.Name}: {ex.Message}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                failures++;
                log.Add("[FAIL] " + ex);
            }
            finally
            {
                try
                {
                    app?.Shutdown();
                }
                finally
                {
                    Environment.SetEnvironmentVariable(legacySettingsEnvVar, originalLegacyDir);
                    Environment.SetEnvironmentVariable(AppInfo.SettingsDirEnvVar, originalSettingsDir);
                    UiMotion.SuppressContinuousAmbient = originalAmbientSuppression;
                }
            }

            string Summary() => $"PAGES-PREVIEW: {images} images, {layoutIssues} layout issue(s), {failures} failure(s)";
            if (outDir != null)
            {
                try
                {
                    using (var report = File.CreateText(Path.Combine(outDir, "pages-preview.txt")))
                    {
                        foreach (string line in log) report.WriteLine(line);
                        report.WriteLine(Summary());
                    }
                }
                catch (Exception ex)
                {
                    failures++;
                    log.Add("[FAIL] Could not write pages-preview.txt: " + ex.Message);
                }
            }
            foreach (string line in log) Console.WriteLine(line);
            Console.WriteLine(Summary());
            return layoutIssues == 0 && failures == 0 ? 0 : 2;
        }

        private static void VerifyCompactNav(ShellAuditSession session)
        {
            var settingsBtn = session.Win.FindName("BtnSettings") as FrameworkElement;
            var versionPill = session.Win.FindName("BrandVersionPill") as FrameworkElement;
            if (settingsBtn == null || !settingsBtn.IsVisible || settingsBtn.ActualWidth < 28)
                throw new InvalidOperationException("Expected the top-right settings button to remain visible.");
            if (versionPill == null || versionPill.Visibility != Visibility.Collapsed)
                throw new InvalidOperationException("Expected the brand version pill to collapse in compact mode.");
        }
    }
}
