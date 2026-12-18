using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using Kompas6API5;
using KompasAPI7;
using Kompas6Constants;
using KompasPdfSigner.Models;

namespace KompasPdfSigner.Services
{
    /// <summary>
    /// Фоновый экспорт чертежей (*.cdw) и спецификаций (*.spw) КОМПАС-3D v23 в PDF.
    /// Всегда запускает отдельный изолированный скрытый экземпляр КОМПАС-3D (не подключается
    /// к открытому рабочему окну пользователя, не сбивает активную вкладку и не экспортирует 3D-модели).
    /// Исходные файлы открываются строго в режиме ReadOnly = true и не изменяются.
    /// </summary>
    public sealed class KompasPdfExporterService : IDisposable
    {
        // 5 = sptBIN_FILE (путь к каталогу исполняемых файлов Bin КОМПАС-3D в API5 ksSystemPath)
        private const int SptBinFile = 5;

        private KompasObject _kompas5;
        private IApplication _app;

        public void EnsureConnected()
        {
            if (_app != null)
            {
                try
                {
                    _ = _app.Visible;
                    EnforceSilentMode();
                    return;
                }
                catch (COMException)
                {
                    ResetComReferences();
                }
            }

            // Всегда создаём новый изолированный фоновый экземпляр КОМПАС-3D.
            // Activator.CreateInstance для KOMPAS.Application.5 запускает отдельный процесс KOMPAS.exe
            // без вмешательства в уже открытое окно пользователя и без расхода дополнительной сетевой лицензии на том же ПК.
            Type t5 = Type.GetTypeFromProgID("KOMPAS.Application.5");
            if (t5 != null)
            {
                _kompas5 = (KompasObject)Activator.CreateInstance(t5);
                _app = (IApplication)_kompas5.ksGetApplication7();
            }
            else
            {
                Type t7 = Type.GetTypeFromProgID("KOMPAS.Application.7")
                    ?? throw new InvalidOperationException("КОМПАС-3D v23 не установлен или не зарегистрирован в системе.");
                _app = (IApplication)Activator.CreateInstance(t7);
            }

            if (_app == null)
                throw new InvalidOperationException("Не удалось инициализировать фоновый экземпляр КОМПАС-3D v23.");

            _app.Visible = false;
            EnforceSilentMode();
        }

        private void EnforceSilentMode()
        {
            if (_app == null)
                return;

            try
            {
                // ksHideMessageNo (2) — автоматически отвечает «Нет / Пропустить» на диалоги
                // вроде «Не найден файл модели», позволяя открывать чертежи и СП без 3D-модели.
                _app.HideMessage = ksHideMessageEnum.ksHideMessageNo;
            }
            catch { }
        }

        /// <summary>
        /// Экспортирует *.cdw или *.spw в PDF и определяет фактический тип основной надписи (Форма 1 или Форма 2).
        /// </summary>
        public StampFormType ExportToPdf(string sourcePath, string targetPdfPath, PdfExportOptions exportOptions = null)
        {
            if (!File.Exists(sourcePath))
                throw new FileNotFoundException("Исходный файл не найден.", sourcePath);

            exportOptions ??= new PdfExportOptions();
            EnsureConnected();

            string ext = Path.GetExtension(sourcePath).ToLowerInvariant();
            bool isSpecExt = ext == ".spw";
            StampFormType detectedForm = isSpecExt ? StampFormType.Form2Specification : StampFormType.Form1Drawing;

            string targetDir = Path.GetDirectoryName(targetPdfPath);
            if (!string.IsNullOrEmpty(targetDir))
                Directory.CreateDirectory(targetDir);

            TryDeleteFile(targetPdfPath);

            IKompasDocument doc = null;
            try
            {
                EnforceSilentMode();

                // 1. Открываем документ в нашем изолированном фоновом экземпляре КОМПАС-3D (ReadOnly = true)
                doc = _app.Documents.Open(sourcePath, Visible: false, ReadOnly: true);
                if (doc == null)
                    throw new InvalidOperationException("КОМПАС-3D не смог открыть документ (файл повреждён, занят или от более новой версии).");

                detectedForm = DetectStampFormFromDocument(doc, isSpecExt);

                // Делаем документ активным в нашем фоновом экземпляре
                try { doc.Active = true; } catch { }

                // Способ 1 (основной): штатный конвертер Pdf2d.dll по уже открытому активному 2D-документу ("")
                // Вызываем только если подтверждено, что активен именно наш целевой 2D-документ.
                if (IsTarget2DDocumentActive(sourcePath))
                {
                    EnforceSilentMode();
                    if (TryExportViaPdf2dConverter(string.Empty, targetPdfPath, exportOptions) &&
                        WaitForValidPdf(targetPdfPath, reject3DPdf: true))
                    {
                        return detectedForm;
                    }
                }

                // Закрываем документ перед попыткой конвертации по пути файла, чтобы снять блокировку файла
                CloseAndReleaseDocument(ref doc);
                TryDeleteFile(targetPdfPath);

                // Способ 2 (резервный): штатный конвертер Pdf2d.dll напрямую по явному пути файла
                EnforceSilentMode();
                if (TryExportViaPdf2dConverter(sourcePath, targetPdfPath, exportOptions) &&
                    WaitForValidPdf(targetPdfPath, reject3DPdf: true))
                {
                    return detectedForm;
                }

                // Способ 3 (последний резерв): повторное открытие и SaveAs со строгой проверкой заголовка %PDF-
                TryDeleteFile(targetPdfPath);
                EnforceSilentMode();
                doc = _app.Documents.Open(sourcePath, Visible: false, ReadOnly: true);
                if (doc != null)
                {
                    try { doc.Active = true; } catch { }
                    try { doc.SaveAs(targetPdfPath); } catch { }

                    if (WaitForValidPdf(targetPdfPath, reject3DPdf: true))
                    {
                        return detectedForm;
                    }
                }

                string diag = DescribeInvalidPdfDiagnostic(targetPdfPath);
                TryDeleteFile(targetPdfPath);
                throw new IOException($"КОМПАС-3D не сформировал корректный 2D PDF ({diag}). Проверьте наличие Pdf2d.dll в папке Bin КОМПАС-3D.");
            }
            catch (COMException comEx)
            {
                if ((uint)comEx.ErrorCode == 0x800706BA || (uint)comEx.ErrorCode == 0x80010105)
                    ResetComReferences();

                throw new InvalidOperationException($"Ошибка COM КОМПАС-3D (0x{comEx.ErrorCode:X8}): {comEx.Message}", comEx);
            }
            finally
            {
                CloseAndReleaseDocument(ref doc);
            }
        }

        private bool IsTarget2DDocumentActive(string expectedSourcePath)
        {
            IKompasDocument active = null;
            try
            {
                active = _app?.ActiveDocument;
                if (active == null)
                    return false;

                // 1 = Чертёж (ksDocumentDrawing), 2 = Фрагмент, 3 = Спецификация (ksDocumentSpecification).
                // 4 = Деталь (.m3d), 5 = Сборка (.a3d) — строго отсекаем.
                int docType = (int)active.DocumentType;
                if (docType != 1 && docType != 2 && docType != 3)
                    return false;

                string activePath = active.PathName;
                if (string.IsNullOrWhiteSpace(activePath))
                    return false;

                return string.Equals(
                    Path.GetFullPath(activePath),
                    Path.GetFullPath(expectedSourcePath),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
            finally
            {
                ReleaseCom(active);
            }
        }

        private static void CloseAndReleaseDocument(ref IKompasDocument doc)
        {
            if (doc == null)
                return;

            try { doc.Close(DocumentCloseOptions.kdDoNotSaveChanges); } catch { }
            ReleaseCom(doc);
            doc = null;
        }

        private static StampFormType DetectStampFormFromDocument(IKompasDocument doc, bool isSpecExt)
        {
            if (isSpecExt)
                return StampFormType.Form2Specification;

            try
            {
                ILayoutSheets sheets = doc.LayoutSheets;
                if (sheets != null && sheets.Count > 0)
                {
                    ILayoutSheet firstSheet = sheets.ItemByNumber[1];
                    if (firstSheet != null)
                    {
                        double styleNum = firstSheet.LayoutStyleNumber;
                        // Стиль 1 — чертёж конструкторский (Форма 1, высота 55 мм).
                        // Стили 2 и 3 в ЕСКД — текстовые документы и спецификации (Форма 2, высота 40 мм).
                        if (Math.Abs(styleNum - 2.0) < 0.01 || Math.Abs(styleNum - 3.0) < 0.01)
                            return StampFormType.Form2Specification;
                    }
                }
            }
            catch { }

            return StampFormType.Form1Drawing;
        }

        private string GetKompasBinDirectory()
        {
            try
            {
                if (_kompas5 != null)
                {
                    string binDir = _kompas5.ksSystemPath(SptBinFile);
                    if (!string.IsNullOrWhiteSpace(binDir) && Directory.Exists(binDir))
                        return binDir;
                }
            }
            catch { }

            // Резервный поиск каталога Bin через запущенный процесс KOMPAS.exe
            try
            {
                var proc = Process.GetProcessesByName("KOMPAS").FirstOrDefault();
                string exePath = proc?.MainModule?.FileName;
                if (!string.IsNullOrEmpty(exePath))
                    return Path.GetDirectoryName(exePath);
            }
            catch { }

            return null;
        }

        private bool TryExportViaPdf2dConverter(
            string inputPathOrEmptyForActive,
            string targetPdfPath,
            PdfExportOptions exportOptions)
        {
            object convParams = null;
            try
            {
                string binDir = GetKompasBinDirectory();
                if (string.IsNullOrWhiteSpace(binDir))
                    return false;

                string pdf2dDll = Path.Combine(binDir, "Pdf2d.dll");
                if (!File.Exists(pdf2dDll))
                    return false;

                IConverter conv = _app.Converter[pdf2dDll];
                if (conv == null)
                    return false;

                // Настраиваем режим цветности, DPI и многостраничность через ConverterParameters(0)
                try
                {
                    convParams = conv.ConverterParameters(0);
                    ApplyPdf2dParameters(convParams, exportOptions);
                }
                catch { }

                TryDeleteFile(targetPdfPath);
                int res = conv.Convert(inputPathOrEmptyForActive, targetPdfPath, 0, false);
                return res == 1 || File.Exists(targetPdfPath);
            }
            catch
            {
                return false;
            }
            finally
            {
                ReleaseCom(convParams);
            }
        }

        private static void ApplyPdf2dParameters(object convParams, PdfExportOptions options)
        {
            if (convParams == null || options == null)
                return;

            // Все листы многолистового чертежа / спецификации в единый PDF
            TrySetComProperty(convParams, "MultiPageOutput", true);

            // Разрешение (DPI): 150, 300, 600, 1200
            int dpi = Math.Clamp(options.Dpi, 72, 2400);
            TrySetComProperty(convParams, "Resolution", dpi);

            // Режим цветности Pdf2d.dll:
            // ColorType: 1 = чёрно-белый, 3 = цветной (как в документе)
            // GrayScale / GreyScale: поддержка обоих вариантов имени свойства в разных версиях КОМПАС SDK
            switch (options.ColorMode)
            {
                case PdfColorMode.Color:
                    TrySetComProperty(convParams, "GrayScale", false);
                    TrySetComProperty(convParams, "GreyScale", false);
                    TrySetComProperty(convParams, "ColorType", 3);
                    break;

                case PdfColorMode.Grayscale:
                    TrySetComProperty(convParams, "ColorType", 3);
                    TrySetComProperty(convParams, "GrayScale", true);
                    TrySetComProperty(convParams, "GreyScale", true);
                    break;

                default: // PdfColorMode.Monochrome
                    TrySetComProperty(convParams, "GrayScale", false);
                    TrySetComProperty(convParams, "GreyScale", false);
                    TrySetComProperty(convParams, "ColorType", 1);
                    break;
            }
        }

        private static void TrySetComProperty(object comObj, string propertyName, object value)
        {
            try
            {
                comObj.GetType().InvokeMember(
                    propertyName,
                    BindingFlags.SetProperty,
                    binder: null,
                    target: comObj,
                    args: new[] { value });
            }
            catch { }
        }

        /// <summary>
        /// Проверяет, что файл является завершённым 2D PDF (начинается с %PDF-, содержит %%EOF
        /// и при reject3DPdf = true не содержит 3D-аннотаций /Subtype /3D, /U3D, /PRC).
        /// </summary>
        private static bool WaitForValidPdf(string path, bool reject3DPdf = true)
        {
            for (int attempt = 0; attempt < 15; attempt++)
            {
                if (IsValidPdfFile(path, reject3DPdf))
                    return true;

                if (attempt == 0 && !File.Exists(path))
                    return false;

                System.Threading.Thread.Sleep(100);
            }

            return IsValidPdfFile(path, reject3DPdf);
        }

        private static bool IsValidPdfFile(string path, bool reject3DPdf)
        {
            try
            {
                if (!File.Exists(path))
                    return false;

                using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                if (fs.Length < 64)
                    return false;

                byte[] header = new byte[5];
                if (fs.Read(header, 0, 5) < 5)
                    return false;

                // Сигнатура PDF: "%PDF-" (25 50 44 46 2D)
                if (header[0] != 0x25 || header[1] != 0x50 || header[2] != 0x44 || header[3] != 0x46 || header[4] != 0x2D)
                    return false;

                int tailLen = (int)Math.Min(1024, fs.Length);
                fs.Seek(-tailLen, SeekOrigin.End);
                byte[] tail = new byte[tailLen];
                int read = fs.Read(tail, 0, tailLen);
                string tailText = Encoding.ASCII.GetString(tail, 0, read);
                if (!tailText.Contains("%%EOF", StringComparison.Ordinal))
                    return false;

                if (reject3DPdf && Contains3DPdfAnnotation(fs))
                    return false;

                return true;
            }
            catch
            {
                return false;
            }
        }

        private static bool Contains3DPdfAnnotation(FileStream fs)
        {
            try
            {
                fs.Seek(0, SeekOrigin.Begin);
                byte[] buf = new byte[65536];
                string carry = string.Empty;
                int bytesRead;
                while ((bytesRead = fs.Read(buf, 0, buf.Length)) > 0)
                {
                    string chunk = carry + Encoding.Latin1.GetString(buf, 0, bytesRead);
                    if (chunk.Contains("/Subtype /3D", StringComparison.Ordinal) ||
                        chunk.Contains("/Subtype/3D", StringComparison.Ordinal) ||
                        chunk.Contains("/U3D", StringComparison.Ordinal) ||
                        chunk.Contains("/PRC", StringComparison.Ordinal))
                    {
                        return true;
                    }
                    carry = chunk.Length > 32 ? chunk.Substring(chunk.Length - 32) : chunk;
                }
            }
            catch { }

            return false;
        }

        private static string DescribeInvalidPdfDiagnostic(string path)
        {
            try
            {
                if (!File.Exists(path))
                    return "выходной файл не был создан";

                var fi = new FileInfo(path);
                if (fi.Length == 0)
                    return "создан пустой файл 0 байт";

                byte[] head = new byte[(int)Math.Min(8, fi.Length)];
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    fs.Read(head, 0, head.Length);
                    if (head.Length >= 5 && head[0] == 0x25 && head[1] == 0x50 && head[2] == 0x44 && head[3] == 0x46 && head[4] == 0x2D)
                    {
                        if (Contains3DPdfAnnotation(fs))
                            return $"сформирован 3D PDF вместо 2D-документа ({fi.Length} байт)";
                    }
                }

                if (head.Length >= 2 && head[0] == 0x50 && head[1] == 0x4B)
                    return $"вместо PDF записан нативный файл КОМПАС (ZIP/PK, {fi.Length} байт)";
                if (head.Length >= 4 && head[0] == 0xD0 && head[1] == 0xCF && head[2] == 0x11 && head[3] == 0xE0)
                    return $"вместо PDF записан нативный файл КОМПАС (OLE, {fi.Length} байт)";

                return $"некорректная структура PDF ({fi.Length} байт, заголовок {BitConverter.ToString(head)})";
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }

        private static void TryDeleteFile(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return;

            try
            {
                if (File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }

        private void ResetComReferences()
        {
            ReleaseCom(_app);
            ReleaseCom(_kompas5);
            _app = null;
            _kompas5 = null;
        }

        private static void ReleaseCom(object obj)
        {
            if (obj != null && Marshal.IsComObject(obj))
            {
                try { Marshal.ReleaseComObject(obj); } catch { }
            }
        }

        public void Dispose()
        {
            if (_app != null)
            {
                try
                {
                    // Сохраняем тихий режим при выходе, чтобы фоновый процесс КОМПАС-3D гарантированно закрылся без диалогов
                    _app.HideMessage = ksHideMessageEnum.ksHideMessageNo;
                    _app.Quit();
                }
                catch { }
            }
            ResetComReferences();
        }
    }
}
