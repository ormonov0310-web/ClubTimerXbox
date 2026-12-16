using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ClubTimerXbox.Models;
using ClubTimerXbox.Services;

namespace ClubTimerXbox
{
    public partial class CashReportWindow : Window
    {
        private readonly CashReportFilter _filter = new CashReportFilter();
        private readonly Func<CashReportFilter, StaffRevenue> _getRevenue;

        public CashReportWindow() : this(CashReportService.BuildStaffRevenue)
        {
        }

        internal CashReportWindow(Func<CashReportFilter, StaffRevenue> getRevenue)
        {
            InitializeComponent();
            _getRevenue = getRevenue;
            MaxWidth = SystemParameters.WorkArea.Width * 0.92;
            MaxHeight = SystemParameters.WorkArea.Height * 0.88;

            _filter.PeriodMode = CashReportPeriodMode.Day;
            DateTime businessDate = BusinessCalendarService.GetBusinessDate(
                ClubClock.Current.LocalNow);
            _filter.SelectedDay = businessDate;
            _filter.SelectedYear = businessDate.Year;
            _filter.SelectedMonth = businessDate.Month;
            _filter.PeriodStart = businessDate;
            _filter.PeriodEnd = businessDate;

            Render();
        }

        private void Render()
        {
            DayPeriodButton.Content = $"День: {_filter.SelectedDay:dd.MM.yyyy}";
            MonthPeriodButton.Content = $"Месяц: {GetMonthTitle(_filter.SelectedYear, _filter.SelectedMonth)}";
            CustomPeriodButton.Content = $"Период: {_filter.PeriodStart:dd.MM}–{_filter.PeriodEnd:dd.MM}";
            SetButtonActive(DayPeriodButton, _filter.PeriodMode == CashReportPeriodMode.Day);
            SetButtonActive(MonthPeriodButton, _filter.PeriodMode == CashReportPeriodMode.Month);
            SetButtonActive(CustomPeriodButton, _filter.PeriodMode == CashReportPeriodMode.CustomPeriod);

            var revenue = _getRevenue(_filter);
            PeriodText.Text = revenue.Period;
            SummaryTotalText.Text = $"{revenue.Total} сом";
            GamesText.Text = $"{revenue.Games} сом";
            ProductsText.Text = $"{revenue.ProductsAndServices} сом";
        }

        private string GetMonthTitle(int year, int month)
        {
            var culture = new CultureInfo("ru-RU");
            string monthName = culture.DateTimeFormat.GetMonthName(month);

            if (string.IsNullOrWhiteSpace(monthName))
                monthName = month.ToString("00");

            monthName = char.ToUpper(monthName[0]) + monthName.Substring(1);

            return $"{monthName} {year}";
        }

        private void SetButtonActive(Button button, bool isActive)
        {
            if (isActive)
            {
                button.Background = new SolidColorBrush(Color.FromRgb(37, 99, 235));
                button.Foreground = Brushes.White;
                button.FontWeight = FontWeights.Bold;
            }
            else
            {
                button.Background = new SolidColorBrush(Color.FromRgb(51, 65, 85));
                button.Foreground = Brushes.White;
                button.FontWeight = FontWeights.SemiBold;
            }
        }

        private void DayPeriodButton_Click(object sender, RoutedEventArgs e)
        {
            var window = new DatePickerWindow(_filter.SelectedDay)
            {
                Owner = this
            };

            bool? result = window.ShowDialog();

            if (result != true)
                return;

            _filter.SelectedDay = window.SelectedDate;
            _filter.PeriodMode = CashReportPeriodMode.Day;

            Render();
        }

        private void MonthPeriodButton_Click(object sender, RoutedEventArgs e)
        {
            var window = new MonthPickerWindow(_filter.SelectedYear, _filter.SelectedMonth)
            {
                Owner = this
            };

            bool? result = window.ShowDialog();

            if (result != true)
                return;

            _filter.SelectedYear = window.SelectedYear;
            _filter.SelectedMonth = window.SelectedMonth;
            _filter.PeriodMode = CashReportPeriodMode.Month;

            Render();
        }

        private void CustomPeriodButton_Click(object sender, RoutedEventArgs e)
        {
            var window = new PeriodPickerWindow(_filter.PeriodStart, _filter.PeriodEnd)
            {
                Owner = this
            };

            bool? result = window.ShowDialog();

            if (result != true)
                return;

            _filter.PeriodStart = window.StartDate;
            _filter.PeriodEnd = window.EndDate;
            _filter.PeriodMode = CashReportPeriodMode.CustomPeriod;

            Render();
        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
