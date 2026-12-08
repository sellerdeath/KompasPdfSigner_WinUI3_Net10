using System;
using KompasPdfSigner.Models;
using Microsoft.UI;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Windows.UI;
using Windows.UI.ViewManagement;

namespace KompasPdfSigner.Services
{
    /// <summary>
    /// Синхронизирует светлую/тёмную тему с Windows (UISettings) и поддерживает ручной переключатель.
    /// Обновляет ElementTheme корневого элемента, кнопки заголовка AppWindowTitleBar и DWM-рамку окна.
    /// </summary>
    public sealed class ThemeHelper
    {
        private readonly UISettings _uiSettings = new UISettings();

        public event Action SystemThemeChanged;

        public ThemeHelper()
        {
            _uiSettings.ColorValuesChanged += (s, e) => SystemThemeChanged?.Invoke();
        }

        public bool IsSystemDarkTheme()
        {
            try
            {
                Color bg = _uiSettings.GetColorValue(UIColorType.Background);
                // Порог яркости (YIQ): тёмный фон системы имеет малую яркость
                double luminance = (0.299 * bg.R) + (0.587 * bg.G) + (0.114 * bg.B);
                return luminance < 128.0;
            }
            catch
            {
                return false;
            }
        }

        public ElementTheme ResolveEffectiveTheme(AppThemePreference preference)
        {
            return preference switch
            {
                AppThemePreference.Light => ElementTheme.Light,
                AppThemePreference.Dark => ElementTheme.Dark,
                _ => IsSystemDarkTheme() ? ElementTheme.Dark : ElementTheme.Light
            };
        }

        public void ApplyTheme(
            FrameworkElement rootElement,
            AppWindow appWindow,
            IntPtr hwnd,
            AppThemePreference preference)
        {
            ElementTheme requested = preference switch
            {
                AppThemePreference.Light => ElementTheme.Light,
                AppThemePreference.Dark => ElementTheme.Dark,
                _ => ElementTheme.Default
            };

            if (rootElement != null)
            {
                rootElement.RequestedTheme = requested;
            }

            ElementTheme effective = ResolveEffectiveTheme(preference);
            bool isDark = effective == ElementTheme.Dark;

            TaskbarHelper.SetImmersiveDarkMode(hwnd, isDark, overrideSystemBorder: preference != AppThemePreference.System);

            if (appWindow != null && AppWindowTitleBar.IsCustomizationSupported())
            {
                var titleBar = appWindow.TitleBar;
                try
                {
                    titleBar.PreferredTheme = TitleBarTheme.UseDefaultAppMode;
                }
                catch { }

                titleBar.ButtonBackgroundColor = Colors.Transparent;
                titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;

                if (isDark)
                {
                    titleBar.ButtonForegroundColor = Color.FromArgb(255, 243, 244, 246);
                    titleBar.ButtonHoverForegroundColor = Colors.White;
                    titleBar.ButtonHoverBackgroundColor = Color.FromArgb(24, 255, 255, 255);
                    titleBar.ButtonPressedForegroundColor = Color.FromArgb(200, 255, 255, 255);
                    titleBar.ButtonPressedBackgroundColor = Color.FromArgb(16, 255, 255, 255);
                    titleBar.ButtonInactiveForegroundColor = Color.FromArgb(255, 148, 163, 184);
                }
                else
                {
                    titleBar.ButtonForegroundColor = Color.FromArgb(255, 31, 41, 55);
                    titleBar.ButtonHoverForegroundColor = Colors.Black;
                    titleBar.ButtonHoverBackgroundColor = Color.FromArgb(16, 0, 0, 0);
                    titleBar.ButtonPressedForegroundColor = Color.FromArgb(200, 0, 0, 0);
                    titleBar.ButtonPressedBackgroundColor = Color.FromArgb(26, 0, 0, 0);
                    titleBar.ButtonInactiveForegroundColor = Color.FromArgb(255, 107, 114, 128);
                }
            }
        }
    }
}
