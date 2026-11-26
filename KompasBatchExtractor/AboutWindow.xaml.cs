using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Navigation;

namespace KompasBatchExtractor
{
    public partial class AboutWindow : Window
    {
        public AboutWindow()
        {
            InitializeComponent();

            var asm = Assembly.GetExecutingAssembly();

            string infoVersion = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(infoVersion))
            {
                int plusIdx = infoVersion.IndexOf('+');
                if (plusIdx > 0) infoVersion = infoVersion.Substring(0, plusIdx);
            }

            string version = !string.IsNullOrWhiteSpace(infoVersion)
                ? infoVersion
                : asm.GetName().Version?.ToString(3) ?? "1.5.9";

            string author = asm.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == "Author")?.Value;
            if (string.IsNullOrWhiteSpace(author))
                author = "Пирогов Е.М.";

            string copyright = asm.GetCustomAttribute<AssemblyCopyrightAttribute>()?.Copyright;
            if (string.IsNullOrWhiteSpace(copyright))
                copyright = $"Copyright © 2026 {author}";

            string license = asm.GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == "License")?.Value;
            if (!string.IsNullOrWhiteSpace(license))
                RunLicenseName.Text = license;

            LblVersion.Text = version;
            LblAuthor.Text = author;
            LblCopyright.Text = copyright;
        }

        private void ShowLicenseViewer(int tabIndex)
        {
            var dlg = new LicenseWindow(tabIndex) { Owner = this };
            dlg.ShowDialog();
        }

        private void OpenOfflineLicense_Click(object sender, RoutedEventArgs e)
        {
            ShowLicenseViewer(0);
        }

        private void OpenOfflineNotice_Click(object sender, RoutedEventArgs e)
        {
            ShowLicenseViewer(1);
        }

        private void BtnLicenseText_Click(object sender, RoutedEventArgs e)
        {
            ShowLicenseViewer(0);
        }

        private void LicenseLink_RequestNavigate(object sender, RequestNavigateEventArgs e)
        {
            try
            {
                Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri)
                {
                    UseShellExecute = true
                });
            }
            catch { }
            e.Handled = true;
        }

        private void BtnClose_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
