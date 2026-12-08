using System;
using System.IO;
using System.Reflection;
using System.Text;

namespace KompasPdfSigner.Services
{
    public static class LegalTextProvider
    {
        public const string SpdxLicenseUrl = "https://spdx.org/licenses/PolyForm-Noncommercial-1.0.0.html";

        private const string LicenseResourceName = "KompasPdfSigner.Legal.LICENSE";
        private const string NoticeResourceName = "KompasPdfSigner.Legal.NOTICE";

        private const string FallbackLicenseText =
            "KompasPdfSigner\r\n" +
            "Copyright (c) 2026 Пирогов Е.М.\r\n\r\n" +
            "Лицензия: PolyForm Noncommercial License 1.0.0\r\n" +
            "SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0\r\n" +
            "Официальный текст: https://spdx.org/licenses/PolyForm-Noncommercial-1.0.0.html\r\n\r\n" +
            "Бесплатное использование, изучение, модификация и распространение разрешены " +
            "исключительно в личных, учебных и иных некоммерческих целях с сохранением уведомления об авторстве.\r\n" +
            "Любое коммерческое и корпоративное использование без письменного разрешения автора запрещено.";

        private const string FallbackNoticeText =
            "KompasPdfSigner\r\n" +
            "Copyright (c) 2026 Пирогов Е.М.\r\n\r\n" +
            "Сторонние компоненты:\r\n" +
            "1. Interop-библиотеки КОМПАС-3D v23 SDK — правообладатель ООО «АСКОН».\r\n" +
            "2. Microsoft.WindowsAppSDK (WinUI 3) — лицензия MIT.\r\n" +
            "3. PDFsharp (v6.2.4) — лицензия MIT.";

        public static string GetLicenseText() => ReadEmbedded(LicenseResourceName, FallbackLicenseText);
        public static string GetNoticeText() => ReadEmbedded(NoticeResourceName, FallbackNoticeText);

        private static string ReadEmbedded(string resourceName, string fallback)
        {
            try
            {
                var asm = Assembly.GetExecutingAssembly();
                using Stream stream = asm.GetManifestResourceStream(resourceName);
                if (stream != null)
                {
                    using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                    string text = reader.ReadToEnd();
                    if (!string.IsNullOrWhiteSpace(text))
                        return text.Trim().Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", Environment.NewLine);
                }
            }
            catch { }

            return fallback;
        }
    }
}
