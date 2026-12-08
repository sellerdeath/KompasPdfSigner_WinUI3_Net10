using System;
using System.IO;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace KompasPdfSigner.Services
{
    /// <summary>
    /// Системные уведомления Windows 10 и Windows 11 (Microsoft.Windows.AppNotifications).
    /// Поддерживает unpackaged-запуск и PublishSingleFile с автоматическим копированием логотипа
    /// в %LOCALAPPDATA% и безопасной деградацией при запуске от имени администратора.
    /// </summary>
    public sealed class AppNotificationService : IDisposable
    {
        private bool _isRegistered;

        /// <summary>
        /// Вызывается при клике по уведомлению или его кнопкам: (action, csvPath).
        /// </summary>
        public event Action<string, string> ActionInvoked;

        public bool IsAvailable => _isRegistered;

        public void Initialize()
        {
            if (_isRegistered)
                return;

            try
            {
                if (!AppNotificationManager.IsSupported())
                    return;

                var manager = AppNotificationManager.Default;
                manager.NotificationInvoked += OnNotificationInvoked;

                Uri iconUri = EnsurePersistentIconUri();
                if (iconUri != null)
                    manager.Register("KompasPdfSigner", iconUri);
                else
                    manager.Register();

                _isRegistered = true;
            }
            catch
            {
                // Например, запуск от имени администратора или ограничения среды —
                // тихо отключаем toast-уведомления, оставляя FlashWindowEx + ITaskbarList3.
                _isRegistered = false;
            }
        }

        public void ShowCompletion(
            bool wasCancelled,
            TimeSpan elapsed,
            int successCount,
            int incompleteCount,
            int errorCount,
            string csvPath)
        {
            if (!_isRegistered)
                return;

            try
            {
                string title = wasCancelled
                    ? "Обработка прервана"
                    : (errorCount > 0 ? "Обработка завершена с ошибками" : "Обработка завершена");

                string line1 = $"Готово PDF: {successCount} | Подписей: {incompleteCount} | Ошибок: {errorCount}";
                string filePart = !string.IsNullOrWhiteSpace(csvPath) ? $" • {Path.GetFileName(csvPath.TrimEnd(Path.DirectorySeparatorChar))}" : string.Empty;
                string line2 = $"Время: {elapsed.ToString(@"hh\:mm\:ss")}{filePart}";

                var builder = new AppNotificationBuilder()
                    .AddArgument("action", "activate")
                    .AddText(title)
                    .AddText(line1)
                    .AddText(line2);

                if (!string.IsNullOrWhiteSpace(csvPath))
                {
                    builder.AddButton(new AppNotificationButton("Открыть папку")
                        .AddArgument("action", "openFolder")
                        .AddArgument("csvPath", csvPath));
                }

                builder.AddButton(new AppNotificationButton("Показать окно")
                    .AddArgument("action", "activate"));

                AppNotificationManager.Default.Show(builder.BuildNotification());
            }
            catch { }
        }

        public void ShowError(string errorMessage)
        {
            if (!_isRegistered)
                return;

            try
            {
                var builder = new AppNotificationBuilder()
                    .AddArgument("action", "activate")
                    .AddText("Ошибка выполнения KompasPdfSigner")
                    .AddText(string.IsNullOrWhiteSpace(errorMessage) ? "Неизвестная ошибка" : errorMessage)
                    .AddButton(new AppNotificationButton("Показать окно")
                        .AddArgument("action", "activate"));

                AppNotificationManager.Default.Show(builder.BuildNotification());
            }
            catch { }
        }

        private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
        {
            try
            {
                string action = "activate";
                string csvPath = string.Empty;

                if (args?.Arguments != null)
                {
                    if (args.Arguments.TryGetValue("action", out string a) && !string.IsNullOrWhiteSpace(a))
                        action = a;
                    if (args.Arguments.TryGetValue("csvPath", out string p) && !string.IsNullOrWhiteSpace(p))
                        csvPath = p;
                }

                ActionInvoked?.Invoke(action, csvPath);
            }
            catch { }
        }

        private static Uri EnsurePersistentIconUri()
        {
            try
            {
                string srcIcon = Path.Combine(AppContext.BaseDirectory, "Assets", "AppLogo.png");
                if (!File.Exists(srcIcon))
                    return null;

                string appDataDir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "KompasPdfSigner");
                Directory.CreateDirectory(appDataDir);

                string targetIcon = Path.Combine(appDataDir, "AppLogo.png");
                File.Copy(srcIcon, targetIcon, overwrite: true);

                return new Uri(targetIcon);
            }
            catch
            {
                return null;
            }
        }

        public void Dispose()
        {
            if (!_isRegistered)
                return;

            try
            {
                var manager = AppNotificationManager.Default;
                manager.NotificationInvoked -= OnNotificationInvoked;
                manager.Unregister();
            }
            catch { }
            finally
            {
                _isRegistered = false;
            }
        }
    }
}
