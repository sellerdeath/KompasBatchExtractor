using System;
using Microsoft.UI.Xaml;

namespace KompasBatchExtractor.Models
{
    public enum DimensionCalculationMode
    {
        /// <summary>
        /// По Центру Масс: L = max(dX, dY, dZ), H = ось с мин. расстоянием от ЦМ до опорной грани (наибольшая устойчивость), W = оставшаяся ось.
        /// При равенстве расстояний приоритет плоскости XY (ось Z), затем ZY (ось X).
        /// </summary>
        CenterOfMassStabilityRule,

        /// <summary>
        /// По п. 2.1 ТЗ: H = dZ, L = max(dX, dY), W = min(dX, dY)
        /// </summary>
        StandardRule2_1
    }

    public enum FileFilterMode
    {
        All,           // *.m3d и *.a3d
        OnlyParts,     // Только *.m3d
        OnlyAssemblies // Только *.a3d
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

    public class AppSettings
    {
        public string LastSourceFolder { get; set; } = "";
        public string LastOutputCsv { get; set; } = "";
        public int CalcModeIndex { get; set; } = 0;
        public int FileFilterIndex { get; set; } = 0;
        public int EncodingIndex { get; set; } = 0;
        public int ThemeModeIndex { get; set; } = 0; // 0 = Системная, 1 = Светлая, 2 = Тёмная
        public bool EnableNotifications { get; set; } = true;
    }

    public class ModelRecord
    {
        public string FileName { get; set; }
        public string FullPath { get; set; }
        public string DocumentType { get; set; } // "Деталь" или "Сборка"
        public string Marking { get; set; }      // Обозначение (без системных разделителей $|)
        public string Name { get; set; }         // Наименование

        public double LengthMm { get; set; }     // L, мм
        public double WidthMm { get; set; }      // W, мм
        public double HeightMm { get; set; }     // H, мм
        public double MassKg { get; set; }       // Масса, кг
        public double VolumeM3 { get; set; }     // Объём, м³

        /// <summary>
        /// Полнота состава модели: true — все компоненты сборки загружены и присутствуют на диске (или это деталь),
        /// false — в сборке отсутствуют/не загружены один или несколько компонентов.
        /// </summary>
        public bool IsCompositionComplete { get; set; } = true;

        /// <summary>
        /// Подробности по отсутствующим/проблемным компонентам сборки (если IsCompositionComplete == false).
        /// </summary>
        public string CompositionNote { get; set; } = string.Empty;

        public bool IsSuccess { get; set; }
        public string ErrorMessage { get; set; }
        public TimeSpan ProcessingTime { get; set; }
    }

    public static class DimensionCalculator
    {
        private const double Tolerance = 1e-3; // Допуск 0.001 мм для сравнения расстояний до ЦМ

        public static (double L, double W, double H) Calculate(
            double x1, double y1, double z1,
            double x2, double y2, double z2,
            double cx, double cy, double cz,
            DimensionCalculationMode mode)
        {
            double dx = Math.Abs(x2 - x1);
            double dy = Math.Abs(y2 - y1);
            double dz = Math.Abs(z2 - z1);

            if (mode == DimensionCalculationMode.StandardRule2_1)
            {
                double h = dz;
                double l = Math.Max(dx, dy);
                double w = Math.Min(dx, dy);
                return (Math.Round(l, 2), Math.Round(w, 2), Math.Round(h, 2));
            }
            else
            {
                double distToPlaneXY = Math.Min(Math.Abs(cz - z1), Math.Abs(z2 - cz));
                double distToPlaneZY = Math.Min(Math.Abs(cx - x1), Math.Abs(x2 - cx));
                double distToPlaneXZ = Math.Min(Math.Abs(cy - y1), Math.Abs(y2 - cy));

                var axes = new[]
                {
                    new { Axis = "X", Size = dx, DistToCm = distToPlaneZY, Priority = 2 },
                    new { Axis = "Y", Size = dy, DistToCm = distToPlaneXZ, Priority = 3 },
                    new { Axis = "Z", Size = dz, DistToCm = distToPlaneXY, Priority = 1 }
                };

                int lIndex = 0;
                for (int i = 1; i < 3; i++)
                {
                    if (axes[i].Size > axes[lIndex].Size + Tolerance)
                    {
                        lIndex = i;
                    }
                }

                double length = axes[lIndex].Size;
                int idx1 = (lIndex + 1) % 3;
                int idx2 = (lIndex + 2) % 3;

                var cand1 = axes[idx1];
                var cand2 = axes[idx2];

                double height, width;

                if (Math.Abs(cand1.DistToCm - cand2.DistToCm) <= Tolerance)
                {
                    if (cand1.Priority < cand2.Priority)
                    {
                        height = cand1.Size;
                        width = cand2.Size;
                    }
                    else
                    {
                        height = cand2.Size;
                        width = cand1.Size;
                    }
                }
                else if (cand1.DistToCm < cand2.DistToCm)
                {
                    height = cand1.Size;
                    width = cand2.Size;
                }
                else
                {
                    height = cand2.Size;
                    width = cand1.Size;
                }

                return (Math.Round(length, 2), Math.Round(width, 2), Math.Round(height, 2));
            }
        }
    }
}
