using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using KompasPdfSigner.Models;
using KompasPdfSigner.Services;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;

namespace KompasPdfSigner
{
    public static class Program
    {
        [STAThread]
        public static void Main(string[] args)
        {
            // Консольный режим: KompasPdfSigner.exe --source "D:\Drawings" --out "D:\SignedPDF" [--profile "ИмяПрофиля"] [--subfolders] [--color bw|color|gray] [--dpi 300]
            if (args != null && args.Length >= 2)
            {
                RunCommandLineMode(args);
                return;
            }

            try
            {
                WinRT.ComWrappersSupport.InitializeComWrappers();

                Application.Start(_ =>
                {
                    var context = new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread());
                    SynchronizationContext.SetSynchronizationContext(context);
                    new App();
                });
            }
            catch (Exception ex)
            {
                WriteStartupErrorLog(ex);
            }
        }

        private static void WriteStartupErrorLog(Exception ex)
        {
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "KompasPdfSigner");
                Directory.CreateDirectory(dir);
                File.WriteAllText(
                    Path.Combine(dir, "startup_error.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Ошибка запуска KompasPdfSigner:{Environment.NewLine}{ex}{Environment.NewLine}");
            }
            catch { }
        }

        private static void RunCommandLineMode(string[] args)
        {
            string sourceFolder = null;
            string outFolder = null;
            string profileName = null;
            bool includeSubfolders = false;
            PdfColorMode? cliColorOverride = null;
            int? cliDpiOverride = null;

            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i].ToLowerInvariant();
                if ((a == "--source" || a == "-s") && i + 1 < args.Length)
                    sourceFolder = args[++i];
                else if ((a == "--out" || a == "-o") && i + 1 < args.Length)
                    outFolder = args[++i];
                else if ((a == "--profile" || a == "-p") && i + 1 < args.Length)
                    profileName = args[++i];
                else if (a == "--subfolders" || a == "-r")
                    includeSubfolders = true;
                else if (a == "--color" && i + 1 < args.Length)
                {
                    string c = args[++i].ToLowerInvariant();
                    cliColorOverride = c switch
                    {
                        "color" or "rgb" => PdfColorMode.Color,
                        "gray" or "grey" => PdfColorMode.Grayscale,
                        _ => PdfColorMode.Monochrome
                    };
                }
                else if (a == "--dpi" && i + 1 < args.Length && int.TryParse(args[++i], out int parsedDpi))
                {
                    cliDpiOverride = Math.Clamp(parsedDpi, 72, 2400);
                }
            }

            if (string.IsNullOrWhiteSpace(sourceFolder) || !Directory.Exists(sourceFolder))
                return;

            if (string.IsNullOrWhiteSpace(outFolder))
                outFolder = Path.Combine(sourceFolder, "Подписанные_PDF");

            Directory.CreateDirectory(outFolder);

            AppSettings settings = SettingsAndLogStore.LoadSettings();
            List<StampRowConfig> rows = settings.CurrentRows;

            if (!string.IsNullOrWhiteSpace(profileName))
            {
                var prof = settings.Profiles.FirstOrDefault(p => string.Equals(p.Name, profileName, StringComparison.OrdinalIgnoreCase));
                if (prof != null && prof.Rows.Count > 0)
                    rows = prof.Rows;
            }

            var exportOptions = new PdfExportOptions
            {
                ColorMode = cliColorOverride ?? (PdfColorMode)Math.Clamp(settings.PdfColorModeIndex, 0, 2),
                Dpi = cliDpiOverride ?? (settings.PdfDpi > 0 ? settings.PdfDpi : 300)
            };

            var pdfSettings = new PdfStampSettings
            {
                Rows = rows,
                FontChoice = (StampFontChoice)Math.Clamp(settings.FontChoiceIndex, 0, 2),
                WhiteoutBeforeWrite = settings.WhiteoutBeforeWrite,
                OffsetXMm = settings.OffsetXMm,
                OffsetYMm = settings.OffsetYMm,
                TopLeftStamp = settings.TopLeftStamp?.Clone() ?? new TopLeftStampConfig()
            };

            var searchOpt = includeSubfolders ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly;
            var files = Directory.EnumerateFiles(sourceFolder, "*.*", searchOpt)
                .Where(f =>
                {
                    string ext = Path.GetExtension(f).ToLowerInvariant();
                    return ext == ".cdw" || ext == ".spw" || ext == ".pdf";
                }).ToList();

            string logPath = Path.Combine(outFolder, $"signing_{DateTime.Now:yyyyMMdd_HHmm}.log");
            var usedTargetPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var kompasExporter = new KompasPdfExporterService();

            foreach (string file in files)
            {
                var started = DateTime.Now;
                string ext = Path.GetExtension(file).ToLowerInvariant();
                string targetPdf = PdfStampSignerService.BuildUniqueOutputPdfPath(sourceFolder, outFolder, file, usedTargetPaths);
                var res = new SignFileResult
                {
                    SourcePath = file,
                    OutputPdfPath = targetPdf,
                    SourceFileName = Path.GetFileName(file),
                    DocumentKind = ext == ".spw" ? "Спецификация (.spw)" : (ext == ".cdw" ? "Чертёж (.cdw)" : "PDF")
                };

                try
                {
                    StampFormType formType;
                    if (ext == ".pdf")
                    {
                        formType = PdfStampSignerService.ResolveFormForExistingPdf(file, settings.PdfFormRuleIndex);
                        var (sizeInfo, filled, signs) = PdfStampSignerService.ApplyStampToPdf(file, targetPdf, formType, pdfSettings);
                        res.AppliedForm = formType;
                        res.SheetSizeInfo = sizeInfo;
                        res.FilledRowsCount = filled;
                        res.SignaturesPlaced = signs;
                    }
                    else
                    {
                        formType = kompasExporter.ExportToPdf(file, targetPdf, exportOptions);
                        var (sizeInfo, filled, signs) = PdfStampSignerService.ApplyStampToPdf(targetPdf, targetPdf, formType, pdfSettings);
                        res.AppliedForm = formType;
                        res.SheetSizeInfo = sizeInfo;
                        res.FilledRowsCount = filled;
                        res.SignaturesPlaced = signs;
                    }
                    res.IsSuccess = true;
                }
                catch (Exception ex)
                {
                    res.IsSuccess = false;
                    res.ErrorMessage = ex.Message;
                }
                finally
                {
                    res.ProcessingTime = DateTime.Now - started;
                    SettingsAndLogStore.AppendLog(logPath, res);
                }
            }
        }
    }
}
