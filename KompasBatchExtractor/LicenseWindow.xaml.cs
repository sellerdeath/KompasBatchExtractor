using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text;
using System.Windows;
using System.Windows.Threading;

namespace KompasBatchExtractor
{
    public partial class LicenseWindow : Window
    {
        private const string LicenseResourceName = "KompasBatchExtractor.Legal.LICENSE";
        private const string NoticeResourceName = "KompasBatchExtractor.Legal.NOTICE";
        private const string SpdxLicenseUrl = "https://spdx.org/licenses/PolyForm-Noncommercial-1.0.0.html";

        private const string FallbackLicenseText =
            "KompasBatchExtractor\r\n" +
            "Copyright (c) 2026 Пирогов Е.М.\r\n\r\n" +
            "Лицензия: PolyForm Noncommercial License 1.0.0\r\n" +
            "SPDX-License-Identifier: PolyForm-Noncommercial-1.0.0\r\n" +
            "Официальный текст: https://spdx.org/licenses/PolyForm-Noncommercial-1.0.0.html\r\n\r\n" +
            "Бесплатное использование, изучение, модификация и распространение разрешены " +
            "исключительно в личных, учебных и иных некоммерческих целях с сохранением уведомления об авторстве.\r\n" +
            "Любое коммерческое и корпоративное использование без письменного разрешения автора запрещено.";

        private const string FallbackNoticeText =
            "KompasBatchExtractor\r\n" +
            "Copyright (c) 2026 Пирогов Е.М.\r\n\r\n" +
            "Сторонние компоненты:\r\n" +
            "1. Interop-библиотеки КОМПАС-3D v23 SDK — правообладатель ООО «АСКОН».\r\n" +
            "2. System.Text.Encoding.CodePages (NuGet, v8.0.0) — лицензия MIT.";

        private readonly DispatcherTimer _copyResetTimer;

        public LicenseWindow(int initialTabIndex = 0)
        {
            InitializeComponent();

            TxtLicense.Text = ReadEmbeddedText(LicenseResourceName, FallbackLicenseText);
            TxtNotice.Text = ReadEmbeddedText(NoticeResourceName, FallbackNoticeText);

            if (initialTabIndex >= 0 && initialTabIndex < TabsLegal.Items.Count)
                TabsLegal.SelectedIndex = initialTabIndex;

            _copyResetTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            _copyResetTimer.Tick += (s, e) =>
            {
                _copyResetTimer.Stop();
                LblCopyFeedback.Text = string.Empty;
            };
        }

        private static string ReadEmbeddedText(string resourceName, string fallbackText)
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
                        return text.Trim();
                }
            }
            catch { }

            return fallbackText;
        }

        private void BtnCopy_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                string textToCopy = TabsLegal.SelectedIndex == 1 ? TxtNotice.Text : TxtLicense.Text;
                Clipboard.SetText(textToCopy ?? string.Empty);
                LblCopyFeedback.Text = "Скопировано в буфер обмена";
                _copyResetTimer.Stop();
                _copyResetTimer.Start();
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Не удалось скопировать текст: {ex.Message}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void BtnOpenOnline_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(SpdxLicenseUrl)
                {
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Не удалось открыть ссылку в браузере: {ex.Message}", "Ошибка", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
