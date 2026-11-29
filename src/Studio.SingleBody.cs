using System;
using System.Windows.Controls;
using System.Windows.Media;

namespace TpmsStudio
{
    public sealed partial class Studio
    {
        static void ShowSingleBodySummary(TextBlock label, SingleBodyFitReport fit, double percent, double wall)
        {
            label.Visibility = Visible(fit != null);
            if (fit == null) return;

            string outcome = fit.WithinTolerance ? "Цель достигнута" : "Ближайший из проверенных вариантов вне допуска";
            double error = Math.Abs(percent-fit.TargetPercent);
            string difference = error > 0 && error < .000001 ? "< 0,000001" : error.ToString("0.######",Ru);
            string composition = fit.BodiesBefore > 1
                ? String.Format(Ru,"В STL одно связное тело. До отбора тел — {0}.",fit.BodiesBefore)
                : "В STL одно связное тело.";
            string text = String.Format(Ru,
                "{0}. Цель {1:G10} %, получено {2:0.#########} % (отклонение {3} п. п., допуск ±{4:G} п. п.).\n" +
                "{5} Стенка {6:0.#######} мм. Число проверенных толщин — {7}.",
                outcome,fit.TargetPercent,percent,difference,Porosity.TolerancePercent,composition,wall,fit.Trials);
            if (!fit.WithinTolerance && fit.NearestBelowPercent.HasValue && fit.NearestAbovePercent.HasValue)
                text += String.Format(Ru," Ближайшие результаты по обе стороны цели — {0:0.####} и {1:0.####} %.",
                    fit.NearestBelowPercent.Value,fit.NearestAbovePercent.Value);
            label.Text = text;
            label.Foreground = fit.WithinTolerance ? Brushes.DarkSlateGray : Brushes.SaddleBrown;
        }
    }
}
