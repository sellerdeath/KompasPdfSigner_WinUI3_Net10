using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using KompasPdfSigner.Models;
using PdfSharp.Drawing;
using PdfSharp.Fonts;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;

namespace KompasPdfSigner.Services
{
    /// <summary>
    /// Заполняет графы «Фамилия», «Подп.» (прозрачный PNG) и «Дата» основной надписи ГОСТ 2.104
    /// на первой странице PDF (Форма 1 для чертежей любых форматов и Форма 2 для спецификаций).
    /// </summary>
    public static class PdfStampSignerService
    {
        private const double MmToPt = 72.0 / 25.4;

        // Геометрия основной надписи ГОСТ 2.104 (мм относительно правого нижнего угла листа):
        // Рамка справа и снизу = 5 мм; ширина основной надписи = 185 мм (левый край = W - 190 мм).
        // Колонки нижней части: [0..17] Роль | [17..40] Фамилия (23 мм) | [40..55] Подп. (15 мм) | [55..65] Дата (10 мм)
        private const double FioOffsetFromRightMm = 173.0;   // 5 + 185 - 17
        private const double FioWidthMm = 23.0;

        private const double SignOffsetFromRightMm = 150.0;  // 5 + 185 - 40
        private const double SignWidthMm = 15.0;

        private const double DateOffsetFromRightMm = 135.0;  // 5 + 185 - 55
        private const double DateWidthMm = 10.0;

        private const double RowHeightMm = 5.0;
        private const double WhiteoutInsetMm = 0.42;         // Отступ от линий таблицы, чтобы не перекрыть чёрную сетку
        private const double SignPaddingMm = 0.35;           // Внутренний отступ PNG-подписи от рамки ячейки

        private static readonly object FontInitLock = new object();
        private static bool _fontResolverInitialized;

        public static void EnsureFontResolver()
        {
            if (_fontResolverInitialized)
                return;

            lock (FontInitLock)
            {
                if (_fontResolverInitialized)
                    return;

                try
                {
                    if (GlobalFontSettings.FontResolver == null)
                        GlobalFontSettings.FontResolver = new WindowsStampFontResolver();
                }
                catch { }

                _fontResolverInitialized = true;
            }
        }

        /// <summary>
        /// Формирует уникальный путь выходного PDF, исключая перезапись при совпадении имён
        /// чертежа (*.cdw), спецификации (*.spw) и готового PDF (*.pdf) в одной папке.
        /// </summary>
        public static string BuildUniqueOutputPdfPath(
            string sourceFolder,
            string outFolder,
            string sourceFile,
            ISet<string> usedTargetPaths)
        {
            string relPath = Path.GetRelativePath(sourceFolder, sourceFile);
            string relDir = Path.GetDirectoryName(relPath) ?? string.Empty;
            string targetDir = string.IsNullOrEmpty(relDir) ? outFolder : Path.Combine(outFolder, relDir);

            string baseName = Path.GetFileNameWithoutExtension(sourceFile);
            string ext = Path.GetExtension(sourceFile).ToLowerInvariant();

            string sourceDir = Path.GetDirectoryName(sourceFile) ?? sourceFolder;
            bool hasSiblingWithSameBaseName = false;
            try
            {
                if (Directory.Exists(sourceDir))
                {
                    foreach (string sibling in Directory.EnumerateFiles(sourceDir))
                    {
                        if (string.Equals(sibling, sourceFile, StringComparison.OrdinalIgnoreCase))
                            continue;

                        string sibExt = Path.GetExtension(sibling).ToLowerInvariant();
                        if (sibExt != ".cdw" && sibExt != ".spw" && sibExt != ".pdf")
                            continue;

                        if (string.Equals(Path.GetFileNameWithoutExtension(sibling), baseName, StringComparison.OrdinalIgnoreCase))
                        {
                            hasSiblingWithSameBaseName = true;
                            break;
                        }
                    }
                }
            }
            catch { }

            string candidateName = baseName;
            if (hasSiblingWithSameBaseName)
            {
                candidateName = ext switch
                {
                    ".spw" => baseName.EndsWith(" СП", StringComparison.OrdinalIgnoreCase) ? $"{baseName} (СП)" : $"{baseName} СП",
                    ".cdw" => $"{baseName} (Чертёж)",
                    _ => $"{baseName} (PDF)"
                };
            }

            string candidatePath = Path.Combine(targetDir, candidateName + ".pdf");
            int counter = 2;
            while (usedTargetPaths != null && !usedTargetPaths.Add(candidatePath))
            {
                candidatePath = Path.Combine(targetDir, $"{candidateName} ({counter}).pdf");
                counter++;
            }

            return candidatePath;
        }

        public static StampFormType ResolveFormForExistingPdf(string pdfPath, int pdfFormRuleIndex)
        {
            if (pdfFormRuleIndex == 1)
                return StampFormType.Form1Drawing;
            if (pdfFormRuleIndex == 2)
                return StampFormType.Form2Specification;

            string name = Path.GetFileNameWithoutExtension(pdfPath) ?? string.Empty;
            string upper = name.ToUpperInvariant();
            if (upper.Contains("СПЕЦИФИКАЦ") ||
                upper.EndsWith(" СП") ||
                upper.EndsWith("_СП") ||
                upper.EndsWith("-СП") ||
                upper.Contains(" СП ") ||
                upper.Contains("_СП_") ||
                upper.Contains(".SPW"))
            {
                return StampFormType.Form2Specification;
            }

            return StampFormType.Form1Drawing;
        }

        /// <summary>
        /// Открывает PDF, заполняет штамп на 1-й странице и сохраняет результат.
        /// </summary>
        public static (string SheetSizeInfo, int FilledRows, int SignaturesPlaced) ApplyStampToPdf(
            string inputPdfPath,
            string outputPdfPath,
            StampFormType formType,
            PdfStampSettings settings)
        {
            EnsureFontResolver();

            bool sameFile = string.Equals(
                Path.GetFullPath(inputPdfPath),
                Path.GetFullPath(outputPdfPath),
                StringComparison.OrdinalIgnoreCase);

            string tempPath = sameFile ? outputPdfPath + ".signing.tmp" : outputPdfPath;
            string outDir = Path.GetDirectoryName(outputPdfPath);
            if (!string.IsNullOrEmpty(outDir))
                Directory.CreateDirectory(outDir);

            using (PdfDocument document = PdfReader.Open(inputPdfPath, PdfDocumentOpenMode.Modify))
            {
                if (document.PageCount == 0)
                    throw new InvalidOperationException("PDF-файл не содержит страниц.");

                PdfPage page = document.Pages[0];
                var (sheetInfo, filledRows, signsPlaced) = DrawStampOnPage(page, formType, settings);

                document.Save(tempPath);

                if (sameFile)
                {
                    File.Move(tempPath, outputPdfPath, overwrite: true);
                }

                return (sheetInfo, filledRows, signsPlaced);
            }
        }

        /// <summary>
        /// Генерирует 2-страничный тестовый PDF (стр. 1: А4 Форма 1 чертёж, стр. 2: А4 Форма 2 спецификация)
        /// с нарисованной сеткой основной надписи ГОСТ 2.104 для мгновенной визуальной проверки шрифта, дат и подписей.
        /// </summary>
        public static void CreateTestPreviewPdf(string outputPdfPath, PdfStampSettings settings)
        {
            EnsureFontResolver();

            using var doc = new PdfDocument();
            doc.Info.Title = "KompasPdfSigner — Проверка заполнения штампа (Форма 1 и Форма 2)";

            // Страница 1: А4 книжный, Форма 1 (чертёж)
            PdfPage p1 = doc.AddPage();
            p1.Size = PdfSharp.PageSize.A4;
            p1.Orientation = PdfSharp.PageOrientation.Portrait;
            DrawGostTestGrid(p1, StampFormType.Form1Drawing, "Тестовый лист — Форма 1 (Чертежи, ГОСТ 2.104, А4)");
            DrawStampOnPage(p1, StampFormType.Form1Drawing, settings);

            // Страница 2: А4 книжный, Форма 2 (спецификация)
            PdfPage p2 = doc.AddPage();
            p2.Size = PdfSharp.PageSize.A4;
            p2.Orientation = PdfSharp.PageOrientation.Portrait;
            DrawGostTestGrid(p2, StampFormType.Form2Specification, "Тестовый лист — Форма 2 (Спецификации, ГОСТ 2.104, А4)");
            DrawStampOnPage(p2, StampFormType.Form2Specification, settings);

            string dir = Path.GetDirectoryName(outputPdfPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            doc.Save(outputPdfPath);
        }

        private static (string SheetSizeInfo, int FilledRows, int SignaturesPlaced) DrawStampOnPage(
            PdfPage page,
            StampFormType formType,
            PdfStampSettings settings)
        {
            double rawW = page.Width.Point;
            double rawH = page.Height.Point;
            int rot = ((page.Rotate % 360) + 360) % 360;

            bool swapped = rot == 90 || rot == 270;
            double visualWPt = swapped ? rawH : rawW;
            double visualHPt = swapped ? rawW : rawH;
            double visualWMm = visualWPt / MmToPt;
            double visualHMm = visualHPt / MmToPt;

            string sheetInfo = $"{visualWMm:0.#}×{visualHMm:0.#} мм";
            int filledRows = 0;
            int signsPlaced = 0;

            (string familyName, XFontStyleEx fontStyle, double fioPtSize, double datePtSize) = settings.FontChoice switch
            {
                StampFontChoice.ArialItalic => (WindowsStampFontResolver.FamilyArialItalic, XFontStyleEx.Regular, 9.2, 8.2),
                StampFontChoice.ArialRegular => (WindowsStampFontResolver.FamilyArialRegular, XFontStyleEx.Regular, 9.2, 8.2),
                _ => (WindowsStampFontResolver.FamilyGost, XFontStyleEx.Regular, 10.5, 9.5)
            };

            var fioFont = new XFont(familyName, fioPtSize, fontStyle);
            var dateFont = new XFont(familyName, datePtSize, fontStyle);

            using XGraphics gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);

            // Приводим систему координат к визуальной (0,0) = левый верхний угол, если страница в PDF повёрнута
            XGraphicsState rootState = gfx.Save();
            if (rot == 90)
            {
                gfx.TranslateTransform(0, rawH);
                gfx.RotateTransform(-90);
            }
            else if (rot == 180)
            {
                gfx.TranslateTransform(rawW, rawH);
                gfx.RotateTransform(180);
            }
            else if (rot == 270)
            {
                gfx.TranslateTransform(rawW, 0);
                gfx.RotateTransform(90);
            }

            foreach (StampRowConfig row in settings.Rows)
            {
                if (!row.IsEnabled)
                    continue;

                if (formType == StampFormType.Form2Specification && !row.SupportsForm2)
                    continue;

                string fio = row.Fio?.Trim() ?? string.Empty;
                string dateText = row.DateText?.Trim() ?? string.Empty;
                string pngPath = row.SignaturePngPath?.Trim() ?? string.Empty;
                bool hasPng = !string.IsNullOrEmpty(pngPath) && File.Exists(pngPath);

                if (string.IsNullOrEmpty(fio) && string.IsNullOrEmpty(dateText) && !hasPng)
                    continue;

                double baseBottomYMm = formType == StampFormType.Form2Specification
                    ? row.Form2BottomYMm
                    : row.Form1BottomYMm;

                double rowBottomYMm = baseBottomYMm + settings.OffsetYMm;
                double fioXMm = visualWMm - FioOffsetFromRightMm + settings.OffsetXMm;
                double signXMm = visualWMm - SignOffsetFromRightMm + settings.OffsetXMm;
                double dateXMm = visualWMm - DateOffsetFromRightMm + settings.OffsetXMm;

                // 1. Ячейка «Фамилия» (23 × 5 мм)
                if (!string.IsNullOrEmpty(fio))
                {
                    if (settings.WhiteoutBeforeWrite)
                        DrawWhiteoutCell(gfx, visualHMm, fioXMm, rowBottomYMm, FioWidthMm, RowHeightMm);

                    DrawFittedText(
                        gfx,
                        fio,
                        fioFont,
                        visualHMm,
                        fioXMm,
                        rowBottomYMm,
                        FioWidthMm,
                        RowHeightMm,
                        padXMm: 0.7,
                        centerHorizontally: false);
                }

                // 2. Ячейка «Подп.» (15 × 5 мм) — прозрачный PNG
                if (hasPng)
                {
                    if (settings.WhiteoutBeforeWrite)
                        DrawWhiteoutCell(gfx, visualHMm, signXMm, rowBottomYMm, SignWidthMm, RowHeightMm);

                    DrawFittedPng(gfx, pngPath, visualHMm, signXMm, rowBottomYMm, SignWidthMm, RowHeightMm);
                    signsPlaced++;
                }

                // 3. Ячейка «Дата» (10 × 5 мм)
                if (!string.IsNullOrEmpty(dateText))
                {
                    if (settings.WhiteoutBeforeWrite)
                        DrawWhiteoutCell(gfx, visualHMm, dateXMm, rowBottomYMm, DateWidthMm, RowHeightMm);

                    DrawFittedText(
                        gfx,
                        dateText,
                        dateFont,
                        visualHMm,
                        dateXMm,
                        rowBottomYMm,
                        DateWidthMm,
                        RowHeightMm,
                        padXMm: 0.45,
                        centerHorizontally: true);
                }

                filledRows++;
            }

            // Дополнительный штамп / картинка от верхнего левого угла листа (наносится и на чертежи, и на спецификации без рамки и белой подложки)
            if (DrawTopLeftStamp(gfx, settings.TopLeftStamp))
            {
                signsPlaced++;
            }

            gfx.Restore(rootState);
            return (sheetInfo, filledRows, signsPlaced);
        }

        private static bool DrawTopLeftStamp(
            XGraphics gfx,
            TopLeftStampConfig stamp)
        {
            if (stamp == null || !stamp.IsEnabled)
                return false;

            if (stamp.WidthMm <= 0.5 || stamp.HeightMm <= 0.5)
                return false;

            string imgPath = stamp.ImagePath?.Trim() ?? string.Empty;
            if (string.IsNullOrEmpty(imgPath) || !File.Exists(imgPath))
                return false;

            using XImage img = LoadCompatibleXImage(imgPath);
            if (img.PixelWidth <= 0 || img.PixelHeight <= 0)
                return false;

            double imgAspect = (double)img.PixelWidth / img.PixelHeight;
            double boxAspect = stamp.WidthMm / stamp.HeightMm;

            double drawWMm, drawHMm;
            if (imgAspect >= boxAspect)
            {
                drawWMm = stamp.WidthMm;
                drawHMm = stamp.WidthMm / imgAspect;
            }
            else
            {
                drawHMm = stamp.HeightMm;
                drawWMm = stamp.HeightMm * imgAspect;
            }

            double drawXMm = stamp.LeftMm + (stamp.WidthMm - drawWMm) / 2.0;
            double drawYMm = stamp.TopMm + (stamp.HeightMm - drawHMm) / 2.0;
            gfx.DrawImage(img, drawXMm * MmToPt, drawYMm * MmToPt, drawWMm * MmToPt, drawHMm * MmToPt);

            return true;
        }


        /// <summary>
        /// Загружает изображение для PDFsharp с автоматическим фолбэком через встроенный в Windows WIC-декодер
        /// (поддерживает CMYK JPG, WebP с расширением .jpg, 16-bit PNG, BMP и др., преобразуя их в 32-битный PNG в памяти).
        /// </summary>
        private static XImage LoadCompatibleXImage(string imagePath)
        {
            try
            {
                return XImage.FromFile(imagePath);
            }
            catch
            {
                byte[] srcBytes = File.ReadAllBytes(imagePath);
                using var inStream = new InMemoryRandomAccessStream();
                inStream.AsStreamForWrite().Write(srcBytes, 0, srcBytes.Length);
                inStream.Seek(0);

                BitmapDecoder decoder = BitmapDecoder.CreateAsync(inStream).AsTask().GetAwaiter().GetResult();
                SoftwareBitmap softBmp = decoder.GetSoftwareBitmapAsync(
                    BitmapPixelFormat.Bgra8,
                    BitmapAlphaMode.Premultiplied).AsTask().GetAwaiter().GetResult();

                using (softBmp)
                {
                    using var outStream = new InMemoryRandomAccessStream();
                    BitmapEncoder encoder = BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, outStream).AsTask().GetAwaiter().GetResult();
                    encoder.SetSoftwareBitmap(softBmp);
                    encoder.FlushAsync().AsTask().GetAwaiter().GetResult();

                    outStream.Seek(0);
                    var ms = new MemoryStream();
                    outStream.AsStreamForRead().CopyTo(ms);
                    ms.Position = 0;
                    return XImage.FromStream(ms);
                }
            }
        }

        private static void DrawWhiteoutCell(
            XGraphics gfx,
            double pageHeightMm,
            double xMm,
            double bottomYMm,
            double widthMm,
            double heightMm)
        {
            double x = (xMm + WhiteoutInsetMm) * MmToPt;
            double y = (pageHeightMm - (bottomYMm + heightMm - WhiteoutInsetMm)) * MmToPt;
            double w = Math.Max(1.0, (widthMm - 2.0 * WhiteoutInsetMm) * MmToPt);
            double h = Math.Max(1.0, (heightMm - 2.0 * WhiteoutInsetMm) * MmToPt);

            gfx.DrawRectangle(XBrushes.White, x, y, w, h);
        }

        private static void DrawFittedText(
            XGraphics gfx,
            string text,
            XFont font,
            double pageHeightMm,
            double xMm,
            double bottomYMm,
            double widthMm,
            double heightMm,
            double padXMm,
            bool centerHorizontally)
        {
            double cellXPt = (xMm + padXMm) * MmToPt;
            double cellTopPt = (pageHeightMm - (bottomYMm + heightMm)) * MmToPt;
            double availWPt = Math.Max(4.0, (widthMm - 2.0 * padXMm) * MmToPt);
            double cellHPt = heightMm * MmToPt;

            XSize measured = gfx.MeasureString(text, font);
            double scaleX = (measured.Width > availWPt && measured.Width > 0.1)
                ? (availWPt / measured.Width)
                : 1.0;

            XGraphicsState state = gfx.Save();
            if (centerHorizontally)
            {
                double centerX = cellXPt + availWPt / 2.0;
                double centerY = cellTopPt + cellHPt / 2.0;
                gfx.TranslateTransform(centerX, centerY);
                if (scaleX < 1.0)
                    gfx.ScaleTransform(scaleX, 1.0);
                gfx.DrawString(text, font, XBrushes.Black, new XRect(-availWPt / (2.0 * scaleX), -cellHPt / 2.0, availWPt / scaleX, cellHPt), XStringFormats.Center);
            }
            else
            {
                double centerY = cellTopPt + cellHPt / 2.0;
                gfx.TranslateTransform(cellXPt, centerY);
                if (scaleX < 1.0)
                    gfx.ScaleTransform(scaleX, 1.0);
                gfx.DrawString(text, font, XBrushes.Black, new XRect(0, -cellHPt / 2.0, availWPt / scaleX, cellHPt), XStringFormats.CenterLeft);
            }
            gfx.Restore(state);
        }

        private static void DrawFittedPng(
            XGraphics gfx,
            string pngPath,
            double pageHeightMm,
            double xMm,
            double bottomYMm,
            double widthMm,
            double heightMm)
        {
            using XImage img = LoadCompatibleXImage(pngPath);
            if (img.PixelWidth <= 0 || img.PixelHeight <= 0)
                return;

            double maxWMm = widthMm - 2.0 * SignPaddingMm;
            double maxHMm = heightMm - 2.0 * SignPaddingMm;

            double imgAspect = (double)img.PixelWidth / img.PixelHeight;
            double cellAspect = maxWMm / maxHMm;

            double drawWMm, drawHMm;
            if (imgAspect >= cellAspect)
            {
                drawWMm = maxWMm;
                drawHMm = maxWMm / imgAspect;
            }
            else
            {
                drawHMm = maxHMm;
                drawWMm = maxHMm * imgAspect;
            }

            double drawXMm = xMm + (widthMm - drawWMm) / 2.0;
            double drawBottomYMm = bottomYMm + (heightMm - drawHMm) / 2.0;
            double drawTopYPt = (pageHeightMm - (drawBottomYMm + drawHMm)) * MmToPt;

            gfx.DrawImage(img, drawXMm * MmToPt, drawTopYPt, drawWMm * MmToPt, drawHMm * MmToPt);
        }

        private static void DrawGostTestGrid(PdfPage page, StampFormType formType, string title)
        {
            double wMm = page.Width.Point / MmToPt;
            double hMm = page.Height.Point / MmToPt;

            using XGraphics gfx = XGraphics.FromPdfPage(page, XGraphicsPdfPageOptions.Append);
            var boldPen = new XPen(XColors.Black, 0.5 * MmToPt);
            var thinPen = new XPen(XColors.Black, 0.25 * MmToPt);
            var labelFont = new XFont(WindowsStampFontResolver.FamilyGost, 8.8, XFontStyleEx.Regular);
            var hdrFont = new XFont(WindowsStampFontResolver.FamilyArialRegular, 11.0, XFontStyleEx.Regular);

            double ToY(double bottomYMm) => (hMm - bottomYMm) * MmToPt;

            // Внешняя рамка листа (20 мм слева, 5 мм сверху/справа/снизу)
            gfx.DrawRectangle(boldPen, 20 * MmToPt, 5 * MmToPt, (wMm - 25) * MmToPt, (hMm - 10) * MmToPt);
            gfx.DrawString(title, hdrFont, XBrushes.DarkSlateGray, new XRect(25 * MmToPt, 14 * MmToPt, (wMm - 35) * MmToPt, 10 * MmToPt), XStringFormats.TopLeft);

            double stampX = wMm - 190.0;
            double stampH = formType == StampFormType.Form2Specification ? 40.0 : 55.0;
            double stampBottom = 5.0;

            // Внешний контур основной надписи (185 × 55 или 185 × 40 мм)
            gfx.DrawRectangle(boldPen, stampX * MmToPt, ToY(stampBottom + stampH), 185 * MmToPt, stampH * MmToPt);

            // Горизонтальные линии левого блока (ширина 65 мм, шаг 5 мм)
            int rowCount = (int)(stampH / 5.0);
            for (int i = 1; i < rowCount; i++)
            {
                double y = ToY(stampBottom + i * 5.0);
                XPen p = (formType == StampFormType.Form1Drawing && (i == 6 || i == 7)) ||
                         (formType == StampFormType.Form2Specification && (i == 5 || i == 6))
                    ? boldPen : thinPen;
                gfx.DrawLine(p, stampX * MmToPt, y, (stampX + 65.0) * MmToPt, y);
            }

            // Вертикальные линии левого блока: 17, 40, 55, 65 мм
            double signTopY = formType == StampFormType.Form2Specification ? 30.0 : 35.0;
            foreach (double dx in new[] { 17.0, 40.0, 55.0, 65.0 })
            {
                double x = (stampX + dx) * MmToPt;
                gfx.DrawLine(boldPen, x, ToY(stampBottom), x, ToY(stampBottom + stampH));
            }
            // Линия 7 мм в верхней части («Изм.» | «Лист»)
            gfx.DrawLine(boldPen, (stampX + 7.0) * MmToPt, ToY(signTopY), (stampX + 7.0) * MmToPt, ToY(stampBottom + stampH));

            // Заголовки колонок таблицы изменений
            double hdrY = signTopY;
            gfx.DrawString("Изм.", labelFont, XBrushes.Black, new XRect(stampX * MmToPt, ToY(hdrY + 5), 7 * MmToPt, 5 * MmToPt), XStringFormats.Center);
            gfx.DrawString("Лист", labelFont, XBrushes.Black, new XRect((stampX + 7) * MmToPt, ToY(hdrY + 5), 10 * MmToPt, 5 * MmToPt), XStringFormats.Center);
            gfx.DrawString("№ докум.", labelFont, XBrushes.Black, new XRect((stampX + 17) * MmToPt, ToY(hdrY + 5), 23 * MmToPt, 5 * MmToPt), XStringFormats.Center);
            gfx.DrawString("Подп.", labelFont, XBrushes.Black, new XRect((stampX + 40) * MmToPt, ToY(hdrY + 5), 15 * MmToPt, 5 * MmToPt), XStringFormats.Center);
            gfx.DrawString("Дата", labelFont, XBrushes.Black, new XRect((stampX + 55) * MmToPt, ToY(hdrY + 5), 10 * MmToPt, 5 * MmToPt), XStringFormats.Center);

            // Подписи строк
            var labels = formType == StampFormType.Form2Specification
                ? new[] { ("Разраб.", 25.0), ("Пров.", 20.0), ("", 15.0), ("Н. контр.", 10.0), ("Утв.", 5.0) }
                : new[] { ("Разраб.", 30.0), ("Пров.", 25.0), ("Т. контр.", 20.0), ("", 15.0), ("Н. контр.", 10.0), ("Утв.", 5.0) };

            foreach (var (lbl, yMm) in labels)
            {
                if (!string.IsNullOrEmpty(lbl))
                {
                    gfx.DrawString(lbl, labelFont, XBrushes.Black,
                        new XRect((stampX + 0.8) * MmToPt, ToY(yMm + 5.0), 15.5 * MmToPt, 5.0 * MmToPt),
                        XStringFormats.CenterLeft);
                }
            }
        }
    }

    /// <summary>
    /// Загружает шрифты с полной поддержкой кириллицы (GOST type A из КОМПАС-3D, ISOCPEUR, Arial) из каталогов шрифтов Windows.
    /// </summary>
    internal sealed class WindowsStampFontResolver : IFontResolver
    {
        public const string FamilyGost = "StampGost";
        public const string FamilyArialItalic = "StampArialItalic";
        public const string FamilyArialRegular = "StampArialRegular";

        private readonly ConcurrentDictionary<string, byte[]> _cache = new ConcurrentDictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        public FontResolverInfo ResolveTypeface(string familyName, bool bold, bool italic)
        {
            if (string.Equals(familyName, FamilyArialItalic, StringComparison.OrdinalIgnoreCase))
                return new FontResolverInfo(FamilyArialItalic);
            if (string.Equals(familyName, FamilyArialRegular, StringComparison.OrdinalIgnoreCase))
                return new FontResolverInfo(FamilyArialRegular);

            return new FontResolverInfo(FamilyGost);
        }

        public byte[] GetFont(string faceName)
        {
            return _cache.GetOrAdd(faceName, LoadBestMatchingFontBytes);
        }

        private static byte[] LoadBestMatchingFontBytes(string faceName)
        {
            string[] candidates = faceName switch
            {
                FamilyArialItalic => new[] { "ariali.ttf", "calibrii.ttf", "segoeuii.ttf", "arial.ttf", "segoeui.ttf" },
                FamilyArialRegular => new[] { "arial.ttf", "calibri.ttf", "segoeui.ttf", "tahoma.ttf" },
                _ => new[]
                {
                    "GOST_A.ttf", "GOST_AU.ttf", "gost_a.ttf", "gosttypea.ttf",
                    "GOST_B.ttf", "GOST_BU.ttf", "gost_b.ttf",
                    "isocpeur.ttf", "ariali.ttf", "arial.ttf", "segoeui.ttf"
                }
            };

            var fontDirs = new List<string>();
            string winFonts = Environment.GetFolderPath(Environment.SpecialFolder.Fonts);
            if (!string.IsNullOrEmpty(winFonts) && Directory.Exists(winFonts))
                fontDirs.Add(winFonts);

            string userFonts = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Microsoft", "Windows", "Fonts");
            if (Directory.Exists(userFonts))
                fontDirs.Add(userFonts);

            // 1. Точный поиск по имени файла
            foreach (string file in candidates)
            {
                foreach (string dir in fontDirs)
                {
                    string full = Path.Combine(dir, file);
                    if (File.Exists(full))
                        return File.ReadAllBytes(full);
                }
            }

            // 2. Поиск по частичному совпадению "gost" (если GOST type A имеет нестандартное имя файла)
            if (string.Equals(faceName, FamilyGost, StringComparison.OrdinalIgnoreCase))
            {
                foreach (string dir in fontDirs)
                {
                    string match = Directory.EnumerateFiles(dir, "*gost*.ttf", SearchOption.TopDirectoryOnly).FirstOrDefault();
                    if (!string.IsNullOrEmpty(match))
                        return File.ReadAllBytes(match);
                }
            }

            // 3. Резерв — любой системный TTF
            foreach (string dir in fontDirs)
            {
                string anyTtf = Directory.EnumerateFiles(dir, "*.ttf", SearchOption.TopDirectoryOnly).FirstOrDefault();
                if (!string.IsNullOrEmpty(anyTtf))
                    return File.ReadAllBytes(anyTtf);
            }

            throw new FileNotFoundException("В системе не найдены TrueType-шрифты (*.ttf) для заполнения штампа PDF.");
        }
    }
}
