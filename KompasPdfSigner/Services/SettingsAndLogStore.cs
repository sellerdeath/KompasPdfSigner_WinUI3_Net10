using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using KompasPdfSigner.Models;

namespace KompasPdfSigner.Services
{
    public static class SettingsAndLogStore
    {
        private static readonly string AppDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "KompasPdfSigner");

        private static readonly string SettingsPath = Path.Combine(AppDataDir, "settings.json");

        public static AppSettings LoadSettings()
        {
            try
            {
                if (File.Exists(SettingsPath))
                {
                    string json = File.ReadAllText(SettingsPath, Encoding.UTF8);
                    var loaded = JsonSerializer.Deserialize<AppSettings>(json);
                    if (loaded != null)
                    {
                        EnsureRowsSchema(loaded);
                        return loaded;
                    }
                }
            }
            catch { }

            var defaults = new AppSettings();
            EnsureRowsSchema(defaults);
            return defaults;
        }

        public static void SaveSettings(AppSettings settings)
        {
            try
            {
                Directory.CreateDirectory(AppDataDir);
                string json = JsonSerializer.Serialize(settings, new JsonSerializerOptions { WriteIndented = true });
                File.WriteAllText(SettingsPath, json, Encoding.UTF8);
            }
            catch { }
        }

        public static void AppendLog(string logPath, SignFileResult r)
        {
            try
            {
                string formLabel = r.AppliedForm == StampFormType.Form2Specification ? "Форма 2 (СП)" : "Форма 1 (Чертёж)";
                string outPdfName = string.IsNullOrWhiteSpace(r.OutputPdfPath) ? string.Empty : Path.GetFileName(r.OutputPdfPath);
                string pdfInfo = !string.IsNullOrEmpty(outPdfName) &&
                                 !string.Equals(outPdfName, Path.ChangeExtension(r.SourceFileName, ".pdf"), StringComparison.OrdinalIgnoreCase)
                    ? $" | PDF: {outPdfName}"
                    : string.Empty;

                string status = r.IsSuccess
                    ? $"OK{pdfInfo} | {r.DocumentKind} | {formLabel} | Лист: {r.SheetSizeInfo} | Строк: {r.FilledRowsCount}, Подписей: {r.SignaturesPlaced}"
                    : $"ОШИБКА | {r.ErrorMessage}";

                string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {r.SourceFileName} | {r.ProcessingTime.TotalSeconds:0.00} сек | {status}";
                File.AppendAllText(logPath, line + Environment.NewLine, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            }
            catch { }
        }

        public static void EnsureRowsSchema(AppSettings settings)
        {
            var template = AppSettings.CreateDefaultRows();
            if (settings.CurrentRows == null || settings.CurrentRows.Count != template.Count)
            {
                var merged = new List<StampRowConfig>();
                foreach (var def in template)
                {
                    var existing = settings.CurrentRows?.Find(r => string.Equals(r.RoleKey, def.RoleKey, StringComparison.OrdinalIgnoreCase));
                    if (existing != null)
                    {
                        existing.RoleLabel = def.RoleLabel;
                        existing.Form1BottomYMm = def.Form1BottomYMm;
                        existing.Form2BottomYMm = def.Form2BottomYMm;
                        existing.SupportsForm2 = def.SupportsForm2;
                        merged.Add(existing);
                    }
                    else
                    {
                        merged.Add(def);
                    }
                }
                settings.CurrentRows = merged;
            }
            else
            {
                for (int i = 0; i < template.Count; i++)
                {
                    settings.CurrentRows[i].RoleKey = template[i].RoleKey;
                    settings.CurrentRows[i].RoleLabel = template[i].RoleLabel;
                    settings.CurrentRows[i].Form1BottomYMm = template[i].Form1BottomYMm;
                    settings.CurrentRows[i].Form2BottomYMm = template[i].Form2BottomYMm;
                    settings.CurrentRows[i].SupportsForm2 = template[i].SupportsForm2;
                }
            }

            if (settings.Profiles == null)
                settings.Profiles = new List<SignerProfile>();
            if (settings.TopLeftStamp == null)
                settings.TopLeftStamp = new TopLeftStampConfig();
        }
    }
}
