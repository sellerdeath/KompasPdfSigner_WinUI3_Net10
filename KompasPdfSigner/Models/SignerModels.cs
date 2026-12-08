using System;
using System.Collections.Generic;
using Microsoft.UI.Xaml;

namespace KompasPdfSigner.Models
{
    public enum StampFormType
    {
        Auto = 0,
        Form1Drawing = 1,
        Form2Specification = 2
    }

    public enum StampFontChoice
    {
        GostTypeA = 0,
        ArialItalic = 1,
        ArialRegular = 2
    }

    public enum PdfColorMode
    {
        Monochrome = 0, // Чёрно-белый (ЕСКД)
        Color = 1,      // Цветной (как в документе)
        Grayscale = 2   // Оттенки серого
    }

    public sealed class PdfExportOptions
    {
        public PdfColorMode ColorMode { get; set; } = PdfColorMode.Monochrome;
        public int Dpi { get; set; } = 300;
    }

    public enum AppThemePreference
    {
        System = 0,
        Light = 1,
        Dark = 2
    }

    public enum LogSeverity
    {
        Info,
        Success,
        Warning,
        Error
    }

    public sealed class LogEntry
    {
        public string FormattedLine { get; set; } = string.Empty;
        public LogSeverity Severity { get; set; } = LogSeverity.Info;

        public Visibility InfoVisibility => Severity == LogSeverity.Info ? Visibility.Visible : Visibility.Collapsed;
        public Visibility SuccessVisibility => Severity == LogSeverity.Success ? Visibility.Visible : Visibility.Collapsed;
        public Visibility WarningVisibility => Severity == LogSeverity.Warning ? Visibility.Visible : Visibility.Collapsed;
        public Visibility ErrorVisibility => Severity == LogSeverity.Error ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>
    /// Настройка одной строки основной надписи ГОСТ 2.104 (Форма 1 — чертежи, Форма 2 — спецификации).
    /// Координаты BottomY заданы в миллиметрах от нижней кромки листа.
    /// </summary>
    public sealed class StampRowConfig
    {
        public string RoleKey { get; set; } = string.Empty;
        public string RoleLabel { get; set; } = string.Empty;
        public bool IsEnabled { get; set; } = true;
        public string Fio { get; set; } = string.Empty;
        public string DateText { get; set; } = string.Empty;
        public string SignaturePngPath { get; set; } = string.Empty;

        public double Form1BottomYMm { get; set; }
        public double Form2BottomYMm { get; set; }
        public bool SupportsForm2 { get; set; } = true;

        public StampRowConfig Clone() => new StampRowConfig
        {
            RoleKey = RoleKey,
            RoleLabel = RoleLabel,
            IsEnabled = IsEnabled,
            Fio = Fio,
            DateText = DateText,
            SignaturePngPath = SignaturePngPath,
            Form1BottomYMm = Form1BottomYMm,
            Form2BottomYMm = Form2BottomYMm,
            SupportsForm2 = SupportsForm2
        };
    }

    public sealed class SignerProfile
    {
        public string Name { get; set; } = "По умолчанию";
        public List<StampRowConfig> Rows { get; set; } = new List<StampRowConfig>();
    }

    /// <summary>
    /// Дополнительный штамп/картинка от верхнего левого угла листа (для чертежей и спецификаций, без рамки и белой подложки).
    /// </summary>
    public sealed class TopLeftStampConfig
    {
        public bool IsEnabled { get; set; } = false;
        public string ImagePath { get; set; } = string.Empty;
        public double LeftMm { get; set; } = 90.0;
        public double TopMm { get; set; } = 6.0;
        public double WidthMm { get; set; } = 70.0;
        public double HeightMm { get; set; } = 25.0;

        public TopLeftStampConfig Clone() => new TopLeftStampConfig
        {
            IsEnabled = IsEnabled,
            ImagePath = ImagePath,
            LeftMm = LeftMm,
            TopMm = TopMm,
            WidthMm = WidthMm,
            HeightMm = HeightMm
        };
    }

    public sealed class PdfStampSettings
    {
        public List<StampRowConfig> Rows { get; set; } = new List<StampRowConfig>();
        public StampFontChoice FontChoice { get; set; } = StampFontChoice.GostTypeA;
        public bool WhiteoutBeforeWrite { get; set; } = true;
        public double OffsetXMm { get; set; } = 0.0;
        public double OffsetYMm { get; set; } = 0.0;
        public TopLeftStampConfig TopLeftStamp { get; set; } = new TopLeftStampConfig();
    }

    public sealed class AppSettings
    {
        public string LastSourceFolder { get; set; } = string.Empty;
        public string LastOutputFolder { get; set; } = string.Empty;
        public int FileFilterIndex { get; set; } = 0;         // 0=Все (.cdw,.spw,.pdf), 1=КОМПАС, 2=.cdw, 3=.spw, 4=.pdf
        public bool IncludeSubfolders { get; set; } = false;
        public int PdfFormRuleIndex { get; set; } = 0;        // Для готовых PDF: 0=Авто, 1=Форма 1, 2=Форма 2
        public int PdfColorModeIndex { get; set; } = 0;       // 0=Чёрно-белый, 1=Цветной, 2=Оттенки серого
        public int PdfDpi { get; set; } = 300;                // 150, 300, 600, 1200
        public int FontChoiceIndex { get; set; } = 0;
        public bool WhiteoutBeforeWrite { get; set; } = true;
        public double OffsetXMm { get; set; } = 0.0;
        public double OffsetYMm { get; set; } = 0.0;
        public int ThemeModeIndex { get; set; } = 0;
        public bool EnableNotifications { get; set; } = true;
        public string SelectedProfileName { get; set; } = "По умолчанию";
        public List<StampRowConfig> CurrentRows { get; set; } = CreateDefaultRows();
        public List<SignerProfile> Profiles { get; set; } = new List<SignerProfile>();
        public TopLeftStampConfig TopLeftStamp { get; set; } = new TopLeftStampConfig();

        public static List<StampRowConfig> CreateDefaultRows()
        {
            string today = DateTime.Now.ToString("dd.MM.yy");
            return new List<StampRowConfig>
            {
                new StampRowConfig { RoleKey = "Dev",    RoleLabel = "Разраб.",   IsEnabled = true,  DateText = today, Form1BottomYMm = 30.0, Form2BottomYMm = 25.0, SupportsForm2 = true  },
                new StampRowConfig { RoleKey = "Check",  RoleLabel = "Пров.",     IsEnabled = true,  DateText = today, Form1BottomYMm = 25.0, Form2BottomYMm = 20.0, SupportsForm2 = true  },
                new StampRowConfig { RoleKey = "TContr", RoleLabel = "Т. контр.", IsEnabled = false, DateText = today, Form1BottomYMm = 20.0, Form2BottomYMm = 0.0,  SupportsForm2 = false },
                new StampRowConfig { RoleKey = "Extra",  RoleLabel = "Доп.",      IsEnabled = false, DateText = today, Form1BottomYMm = 15.0, Form2BottomYMm = 15.0, SupportsForm2 = true  },
                new StampRowConfig { RoleKey = "NContr", RoleLabel = "Н. контр.", IsEnabled = true,  DateText = today, Form1BottomYMm = 10.0, Form2BottomYMm = 10.0, SupportsForm2 = true  },
                new StampRowConfig { RoleKey = "Appr",   RoleLabel = "Утв.",      IsEnabled = true,  DateText = today, Form1BottomYMm = 5.0,  Form2BottomYMm = 5.0,  SupportsForm2 = true  },
            };
        }
    }

    public sealed class SignFileResult
    {
        public string SourcePath { get; set; } = string.Empty;
        public string OutputPdfPath { get; set; } = string.Empty;
        public string SourceFileName { get; set; } = string.Empty;
        public string DocumentKind { get; set; } = string.Empty; // "Чертёж (.cdw)", "Спецификация (.spw)", "PDF"
        public StampFormType AppliedForm { get; set; }
        public string SheetSizeInfo { get; set; } = string.Empty;
        public int FilledRowsCount { get; set; }
        public int SignaturesPlaced { get; set; }
        public bool IsSuccess { get; set; }
        public string ErrorMessage { get; set; } = string.Empty;
        public TimeSpan ProcessingTime { get; set; }
    }
}
