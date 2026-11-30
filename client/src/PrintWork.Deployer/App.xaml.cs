using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Windows;
using PrintWork.Core.Services;
using PrintWork.Deployer.Core.Contracts;
using PrintWork.Deployer.Resources;
using PrintWork.Deployer.Themes;
using PrintWork.Deployer.Views;

namespace PrintWork.Deployer
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs args)
        {
            ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            base.OnStartup(args);
            if (args.Args.Length == 2 && args.Args[0] == "--ui-smoke")
            {
                Shutdown(SmokeScreenshotRunner.Run(args.Args[1]));
                return;
            }

            DeployerThemeManager.Apply(ThemeMode.Auto);
            try
            {
                string folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "PrintWork", "Deployer");
                var session = new DeployerSession(folder, () => MainWindow);
                var window = new MainWindow(session);
                MainWindow = window;
                window.Language = System.Windows.Markup.XmlLanguage.GetLanguage(CultureInfo.GetCultureInfo("vi-VN").IetfLanguageTag);
                window.Show();
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is DeployerException)
            {
                MessageBox.Show(LocExtension.Get("StartupFailed"), LocExtension.Get("AppTitle"),
                    MessageBoxButton.OK, MessageBoxImage.Error);
                Shutdown(1);
            }
        }
    }
}
