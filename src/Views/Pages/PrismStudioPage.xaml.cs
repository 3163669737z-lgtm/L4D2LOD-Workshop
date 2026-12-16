using System;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using LodStudio.Services;

namespace LodStudio.Views.Pages
{
    public partial class PrismStudioPage : StudioPageBase
    {
        private readonly Button[] _themeChoices;
        private readonly Button[] _motionChoices;

        public PrismStudioPage()
        {
            InitializeComponent();
            InitializeStudio(SubTabButtons, SubTabTrack, SubTabIndicator, SubPageScroll, OpticsPanel, HabitsPanel);
            MountPrismCards(ThemeCard, MotionCard, TokenCard, HabitsCard, ShortcutsCard, AboutCard);

            _themeChoices = ThemeChoices.Children.OfType<Button>().ToArray();
            _motionChoices = MotionChoices.Children.OfType<Button>().ToArray();

            Loaded += OnLoaded;
            Unloaded += OnUnloaded;
        }

        protected override void ReadSettings()
        {
            int tier = Settings.Animations ? Settings.MotionTier : 0;
            UiMotion.SetMotionTier(tier);
            SelectChoice(_themeChoices, Settings.ThemeMode);
            RestoreTasksToggle.IsChecked = Settings.RestoreTasks;
            SelectChoice(_motionChoices, _motionChoices.Length - 1 - Math.Max(0, Math.Min(3, tier)));
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            ThemeService.ThemeChanged += OnThemeChanged;
            SyncFromSettings();
        }

        private void OnUnloaded(object sender, RoutedEventArgs e)
        {
            ThemeService.ThemeChanged -= OnThemeChanged;
        }

        private void OnThemeChanged(object sender, EventArgs e)
        {
            if (Settings != null) SelectChoice(_themeChoices, Settings.ThemeMode);
        }

        private void OnThemeClick(object sender, RoutedEventArgs e)
        {
            if (!CanSave) return;
            int mode = Array.IndexOf(_themeChoices, (Button)sender);
            Settings.ThemeMode = mode;
            _vm.SetThemeMode(mode);
            SelectChoice(_themeChoices, mode);
        }

        private void OnMotionClick(object sender, RoutedEventArgs e)
        {
            if (!CanSave) return;
            int tier = _motionChoices.Length - 1 - Array.IndexOf(_motionChoices, (Button)sender);
            Settings.MotionTier = tier;
            Settings.Animations = tier > 0;
            UiMotion.SetMotionTier(tier);
            Save();
            SelectChoice(_motionChoices, _motionChoices.Length - 1 - tier);
        }

        private void OnRestoreTasksClick(object sender, RoutedEventArgs e)
        {
            if (!CanSave) return;
            Settings.RestoreTasks = RestoreTasksToggle.IsChecked == true;
            Save();
        }

        private void OnOpenSettingsClick(object sender, RoutedEventArgs e) => OpenSettingsFolder();
        private void OnHelpClick(object sender, RoutedEventArgs e) => _vm?.Commands.Help.Execute(null);
        private void OnManualClick(object sender, RoutedEventArgs e) => _vm?.Commands.OpenManual.Execute(null);
    }
}
