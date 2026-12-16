using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LodStudio.Controls;
using LodStudio.Engine;
using LodStudio.Services;
using LodStudio.Views;

namespace LodStudio.Views.Settings
{
    /// <summary>
    /// LOD 高级页：生成开关、保留清单、跳过主模型和并行进程数。
    /// 跳过清单来自当前队列里能找到的根 QC（<see cref="LodStudio.ViewModels.ShellViewModel.CollectQcCandidatesAsync"/>）。
    /// </summary>
    public partial class SettingsPageAdvanced : SettingsPageBase
    {
        public SettingsPageAdvanced()
        {
            InitializeComponent();
            SegProfile.SetItems(new[]
            {
                new SegOption("轮廓精保"),
                new SegOption("均衡高效"),
                new SegOption("极致减面")
            }, 1);
            SegShadowMode.SetItems(new[] { new SegOption("独立阴影"), new SegOption("复用已有 LOD") }, 0);
        }

        protected override void OnAttached()
        {
            SegProfile.SelectedIndexChanged += OnProfileChanged;
            SegShadowMode.SelectedIndexChanged += OnShadowModeChanged;
            ChkAdaptiveBudget.Checked += OnAdaptiveBudgetChanged;
            ChkAdaptiveBudget.Unchecked += OnAdaptiveBudgetChanged;
            ChkVertexUpdates.Checked += OnVertexUpdatesChanged;
            ChkVertexUpdates.Unchecked += OnVertexUpdatesChanged;
            ChkAntiClipping.Checked += OnAntiClippingChanged;
            ChkAntiClipping.Unchecked += OnAntiClippingChanged;
            TxtKeepOriginalModels.LostKeyboardFocus += delegate { SaveKeepOriginalModels(); };
            TxtKeepOriginalModels.KeyDown += OnKeepOriginalModelsKeyDown;
            ChkForce.Checked += OnForceChanged;
            ChkForce.Unchecked += OnForceChanged;
            ChkCompile.Checked += OnCompileChanged;
            ChkCompile.Unchecked += OnCompileChanged;
            ChkNofacial.Checked += OnNofacialChanged;
            ChkNofacial.Unchecked += OnNofacialChanged;
            ChkShadowLod.Checked += OnShadowLodChanged;
            ChkShadowLod.Unchecked += OnShadowLodChanged;
            ChkSkipMain.Checked += OnSkipMainChanged;
            ChkSkipMain.Unchecked += OnSkipMainChanged;
            BtnPickSkip.Click += OnPickSkip;
            TxtCollapseBones.TextChanged += delegate { UpdateCollapseUi(); };
            TxtCollapseBones.LostKeyboardFocus += delegate { SaveCollapseBones(); };
            TxtCollapseBones.KeyDown += OnCollapseBonesKeyDown;
            BtnFillL4d2Hands.Click += OnFillL4d2Hands;

            Win.AttachNumberBox(TxtShadowRatio, 5, 60,
                () => ShadowRatioPercent, v => Settings.ShadowLodRatio = v / 100.0, false);
            Win.AttachNumberBox(TxtShadowReuseLevel, 0, QcWriter.MaxVisibleLodsWithShadow,
                () => Settings.ShadowLodReuseLevel, v => Settings.ShadowLodReuseLevel = v, false);
            Win.AttachNumberBox(TxtNoFacialFrom, 1, LodPlan.MaxLevels,
                () => Settings.NoFacialFromLevel, v => Settings.NoFacialFromLevel = v, false);
            Win.AttachNumberBox(TxtCollapseFrom, 1, LodPlan.MaxLevels,
                () => Settings.CollapseBonesFromLevel, v => Settings.CollapseBonesFromLevel = v, false);
            Win.AttachNumberBox(TxtAutoTarget, 1000, 200000,
                () => Settings.AutoTargetTriangles, v => Settings.AutoTargetTriangles = v, false);
            Win.AttachNumberBox(TxtAutoMinSavings, 1, 50,
                () => Settings.AutoMinSavingsPercent, v => Settings.AutoMinSavingsPercent = v, false);
            Win.AttachNumberBox(TxtWorkers, 0, 16,
                delegate { return Settings.Workers; },
                delegate (int v) { Settings.Workers = v; },
                false);
        }

        private int ShadowRatioPercent => (int)Math.Round(Settings.ShadowLodRatio * 100.0, MidpointRounding.AwayFromZero);

        public override void SyncFromSettings()
        {
            if (Settings == null) return;
            Syncing = true;
            try
            {
                SegProfile.SelectedIndex = Settings.EffectiveReductionProfile();
                ChkAdaptiveBudget.IsChecked = Settings.AdaptiveTriangleBudget;
                ChkVertexUpdates.IsChecked = Settings.AllowVertexUpdates;
                ChkAntiClipping.IsChecked = Settings.AntiClipping;
                TxtKeepOriginalModels.Text = Settings.KeepOriginalModels;
                ChkForce.IsChecked = Settings.ForceOverwriteLod;
                ChkCompile.IsChecked = Settings.CompileAfter;
                ChkNofacial.IsChecked = Settings.NoFacial;
                TxtNoFacialFrom.Text = Settings.NoFacialFromLevel.ToString(CultureInfo.InvariantCulture);
                UpdateNofacialUi();
                ChkShadowLod.IsChecked = Settings.GenerateShadowLod;
                SegShadowMode.SelectedIndex = Settings.ShadowLodMode;
                TxtShadowRatio.Text = ShadowRatioPercent.ToString(CultureInfo.InvariantCulture);
                TxtShadowReuseLevel.Text = Settings.ShadowLodReuseLevel.ToString(CultureInfo.InvariantCulture);
                RefreshShadowPanels();
                ChkSkipMain.IsChecked = Settings.SkipMainModel;
                TxtCollapseBones.Text = Settings.CollapseBones;
                TxtCollapseFrom.Text = Settings.CollapseBonesFromLevel.ToString(CultureInfo.InvariantCulture);
                UpdateCollapseUi();
                TxtAutoTarget.Text = Settings.AutoTargetTriangles.ToString(CultureInfo.InvariantCulture);
                TxtAutoMinSavings.Text = Settings.AutoMinSavingsPercent.ToString(CultureInfo.InvariantCulture);
                TxtWorkers.Text = Settings.Workers.ToString(CultureInfo.InvariantCulture);
                UpdateSkipUi();
            }
            finally { Syncing = false; }
        }

        // ─────────────────────────── 开关 ───────────────────────────

        private void OnProfileChanged(object sender, EventArgs e)
        {
            if (Syncing || Settings == null) return;
            Settings.ReductionProfile = SegProfile.SelectedIndex;
            Settings.QualityFirst = Settings.ReductionProfile != 2;
            Apply(false);
        }

        private void OnAdaptiveBudgetChanged(object sender, RoutedEventArgs e)
        {
            if (Syncing || Settings == null) return;
            Settings.AdaptiveTriangleBudget = ChkAdaptiveBudget.IsChecked == true;
            Apply(false);
        }

        private void OnVertexUpdatesChanged(object sender, RoutedEventArgs e)
        {
            if (Syncing || Settings == null) return;
            Settings.AllowVertexUpdates = ChkVertexUpdates.IsChecked == true;
            Apply(false);
        }

        private void OnAntiClippingChanged(object sender, RoutedEventArgs e)
        {
            if (Syncing || Settings == null) return;
            Settings.AntiClipping = ChkAntiClipping.IsChecked == true;
            Apply(false);
        }

        private void OnKeepOriginalModelsKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            SaveKeepOriginalModels();
        }

        private void SaveKeepOriginalModels()
        {
            if (Syncing || Settings == null) return;
            string paths = TxtKeepOriginalModels.Text.Trim();
            if (paths == Settings.KeepOriginalModels) return;
            Settings.KeepOriginalModels = paths;
            Apply(false);
        }

        private void OnForceChanged(object sender, RoutedEventArgs e)
        {
            if (Syncing || Settings == null) return;
            Settings.ForceOverwriteLod = ChkForce.IsChecked == true;
            Apply(Settings.ForceOverwriteLod);
        }

        private void OnCompileChanged(object sender, RoutedEventArgs e)
        {
            if (Syncing || Settings == null) return;
            Settings.CompileAfter = ChkCompile.IsChecked == true;
            if (Settings.CompileAfter && string.IsNullOrEmpty(Settings.NekomdlPath))
                Win.Shell.Toast("已开启试编译", "还需要在「引擎与编译」页指定编译器路径，否则运行时会被拦下", ToastTone.Warn);
            Apply(false);
        }

        private void OnNofacialChanged(object sender, RoutedEventArgs e)
        {
            if (Syncing || Settings == null) return;
            Settings.NoFacial = ChkNofacial.IsChecked == true;
            UpdateNofacialUi();
            Apply(false);
        }

        private bool ShouldAnimateReveal => !Syncing && IsLoaded && Win != null && Win.AnimationsEnabled;

        private void UpdateNofacialUi()
        {
            bool on = ChkNofacial.IsChecked == true;
            PanelNoFacialFrom.IsEnabled = on;
            UiMotion.AnimateParentChildReveal(PanelNoFacialFrom, on, ShouldAnimateReveal);
        }

        private void OnShadowLodChanged(object sender, RoutedEventArgs e)
        {
            if (Syncing || Settings == null) return;
            Settings.GenerateShadowLod = ChkShadowLod.IsChecked == true;
            RefreshShadowPanels();
            Apply(false);
        }

        private void OnShadowModeChanged(object sender, EventArgs e)
        {
            if (Syncing || Settings == null) return;
            Settings.ShadowLodMode = SegShadowMode.SelectedIndex;
            RefreshShadowPanels();
            Apply(false);
        }

        private void RefreshShadowPanels()
        {
            bool on = ChkShadowLod.IsChecked == true;
            bool animate = ShouldAnimateReveal;
            PanelShadowSub.IsEnabled = on;
            UiMotion.AnimateParentChildReveal(PanelShadowSub, on, animate);
            bool reuse = Settings.ShadowLodMode == (int)ShadowLodMode.ReuseExistingLod;
            UiMotion.AnimateParentChildReveal(PanelShadowRatio, on && !reuse, animate && on);
            UiMotion.AnimateParentChildReveal(PanelShadowReuse, on && reuse, animate && on);
        }

        private void OnCollapseBonesKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            SaveCollapseBones();
        }

        private void OnFillL4d2Hands(object sender, RoutedEventArgs e)
        {
            TxtCollapseBones.Text = "ValveBiped.Bip01_L_Hand|ValveBiped.Bip01_R_Hand";
            SaveCollapseBones();
        }

        private void SaveCollapseBones()
        {
            if (Syncing || Settings == null) return;
            string bones = TxtCollapseBones.Text.Trim();
            UpdateCollapseUi();
            if (bones == Settings.CollapseBones) return;
            Settings.CollapseBones = bones;
            Apply(false);
        }

        private void UpdateCollapseUi()
        {
            bool hasBones = !string.IsNullOrWhiteSpace(TxtCollapseBones.Text);
            PanelCollapseFrom.IsEnabled = hasBones;
            UiMotion.AnimateParentChildReveal(PanelCollapseFrom, hasBones, ShouldAnimateReveal);
        }

        private void OnSkipMainChanged(object sender, RoutedEventArgs e)
        {
            if (Syncing || Settings == null) return;
            Settings.SkipMainModel = ChkSkipMain.IsChecked == true;
            UpdateSkipUi();
            Apply(Settings.SkipMainModel);
        }

        // ─────────────────────────── 跳过清单 ───────────────────────────

        private void UpdateSkipUi()
        {
            if (Settings == null) return;
            bool on = ChkSkipMain.IsChecked == true;
            int count = Settings.SkipMainQcs == null ? 0 : Settings.SkipMainQcs.Count;

            BtnPickSkip.IsEnabled = on;
            PanelSkip.IsEnabled = on;
            UiMotion.AnimateParentChildReveal(PanelSkip, on, ShouldAnimateReveal);
            if (!on) return;
            if (count == 0)
            {
                TxtSkipCount.Text = "未选择 QC";
                TxtSkipCount.SetResourceReference(TextBlock.ForegroundProperty, "Brush.InkFaint");
            }
            else
            {
                TxtSkipCount.Text = "已选择 " + count.ToString(CultureInfo.InvariantCulture) + " 个 QC";
                TxtSkipCount.SetResourceReference(TextBlock.ForegroundProperty, "Brush.InkSoft");
            }
            TxtSkipHint.Text = "仅跳过所选 QC 的 $model，其余部件照常减面。";
            TxtSkipHint.SetResourceReference(TextBlock.ForegroundProperty, "Brush.InkFaint");
        }

        private void OnPickSkip(object sender, RoutedEventArgs e)
        {
            BtnPickSkip.IsEnabled = false;
            try
            {
                var dlg = new SkipMainPickerWindow(Win);
                if (dlg.ShowDialog() == true)
                {
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    var list = new List<string>();
                    foreach (var raw in dlg.SelectedPaths)
                    {
                        string full;
                        try { full = FileUtil.Normalize(raw); } catch { full = raw; }
                        if (string.IsNullOrEmpty(full)) continue;
                        if (seen.Add(full)) list.Add(full);
                    }
                    list.Sort(StringComparer.OrdinalIgnoreCase);
                    Settings.SkipMainQcs = list;
                    Apply(false);
                    SyncFromSettings();
                    Win.Shell.Toast("已保存跳过清单",
                        list.Count == 0 ? "清单已清空，所有 QC 都会生成主模型 LOD" : "共 " + list.Count.ToString(CultureInfo.InvariantCulture) + " 个 QC",
                        ToastTone.Ok);
                }
            }
            catch (Exception ex)
            {
                Win.Shell.Toast("无法打开跳过清单", ex.Message, ToastTone.Err);
            }
            finally
            {
                BtnPickSkip.IsEnabled = ChkSkipMain.IsChecked == true;
            }
        }
    }
}
