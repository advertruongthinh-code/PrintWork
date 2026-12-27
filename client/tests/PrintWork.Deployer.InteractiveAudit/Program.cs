using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using PrintWork.Core.Services;
using PrintWork.Deployer.Resources;
using PrintWork.Deployer.Themes;

namespace PrintWork.Deployer.InteractiveAudit
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            string output = args.Length == 1 ? args[0] : ".";
            Directory.CreateDirectory(output);
            string reportPath = Path.Combine(output, "audit-report.txt");
            using var report = new StreamWriter(reportPath);
            var app = new App();
            app.InitializeComponent();
            app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            try
            {
                foreach (ThemeMode mode in new[] { ThemeMode.Light, ThemeMode.Dark })
                {
                    DeployerThemeManager.Apply(mode);
                    CheckContrast();
                    for (int screen = 0; screen < SmokeScreenshotRunner.ScreenCount; screen++)
                    {
                        using DeployerSession session = SmokeScreenshotRunner.MakeFixture();
                        Window window = SmokeScreenshotRunner.MakeWindow(session, screen);
                        window.ShowInTaskbar = false;
                        try
                        {
                            window.Show();
                            window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
                            window.UpdateLayout();
                            AuditScreen(window, screen);
                            report.WriteLine("PASS " + mode + " screen " + (screen + 1));
                        }
                        finally
                        {
                            window.Close();
                        }
                    }
                }

                return 0;
            }
            catch (Exception error)
            {
                report.WriteLine(error);
                return 1;
            }
            finally
            {
                app.Shutdown();
            }
        }

        private static void AuditScreen(Window window, int screen)
        {
            var controls = Descendants(window).OfType<Control>().Where(c => c.IsVisible && c.IsTabStop &&
                (c is TextBox || c is PasswordBox || c is ComboBox || c is Button || c is CheckBox)).ToArray();
            Require(controls.Length > 0, "No actionable controls were visible on screen " + screen);
            foreach (Control control in controls)
            {
                AutomationPeer peer = UIElementAutomationPeer.CreatePeerForElement(control);
                Require(!string.IsNullOrWhiteSpace(peer?.GetName()),
                    "Missing accessible name for " + control.GetType().Name + " (" + control.Name + ") on screen " + screen);
            }

            if (screen == 0)
            {
                Control[] inputs = controls.Where(c => c is TextBox || c is PasswordBox).ToArray();
                Require(inputs.Select(c => c.Name).SequenceEqual(new[] { "NasHost", "NasPort", "NasUser", "NasPassword" }),
                    "Connection fields are not in reading order.");
                inputs[0].Focus();
                Require(ReferenceEquals(inputs[0].PredictFocus(FocusNavigationDirection.Down), inputs[2]),
                    "The next row does not start at the administrator account.");
                Require(inputs[0].MoveFocus(new TraversalRequest(FocusNavigationDirection.Next)) && inputs[1].IsKeyboardFocused,
                    "Tab from the NAS address should land on the SSH port.");
            }

            if (screen is 5 or 9)
            {
                // The data tab, on screen 9 with a repair command under its message.
                TextBox? command = controls.OfType<TextBox>().SingleOrDefault();
                Require((command is not null) == (screen == 9), "The repair command must show exactly when there is one.");
                if (command is not null)
                {
                    command.Focus();
                    command.SelectAll();
                    Require(command.IsKeyboardFocused && command.IsReadOnly && command.SelectedText.StartsWith("sudo install ", StringComparison.Ordinal),
                        "The repair command must be read only, and selectable with the keyboard.");
                }
            }

            if (screen == 7)
            {
                Require(!controls.OfType<Button>().Any(button => button.IsDefault),
                    "First-use trust must require an explicit choice.");
            }

            if (screen == 2)
            {
                Require(!controls.OfType<Button>().Any(button => Equals(button.Content, LocExtension.Get("AclPreviewApply"))),
                    "ACL writes must be hidden with default settings.");
            }

            if (screen == 3)
            {
                // Exercise the deployment activity bar using the local wizard fixture.
                ProgressBar progress = Descendants(window).OfType<ProgressBar>().Single();
                progress.SetCurrentValue(UIElement.VisibilityProperty, Visibility.Visible);
                progress.SetCurrentValue(ProgressBar.IsIndeterminateProperty, true);
                window.UpdateLayout();
                BaseValueSource templateSource = DependencyPropertyHelper.GetValueSource(progress, Control.TemplateProperty).BaseValueSource;
                Require(progress.IsVisible && progress.IsIndeterminate &&
                    templateSource is BaseValueSource.DefaultStyle or BaseValueSource.DefaultStyleTrigger,
                    "The running deployment must keep the platform's animated progress template.");
            }

            if (screen == 8)
            {
                Require(controls.OfType<TextBox>().Single().IsReadOnly, "ACL preview must be read only.");
                Require(controls.OfType<Button>().Any(button => button.IsCancel) &&
                    !controls.OfType<Button>().Any(button => button.IsDefault), "ACL writes must require an explicit choice.");
            }
        }

        private static IEnumerable<DependencyObject> Descendants(DependencyObject parent)
        {
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                DependencyObject child = VisualTreeHelper.GetChild(parent, i);
                yield return child;
                foreach (DependencyObject nested in Descendants(child))
                {
                    yield return nested;
                }
            }
        }

        private static void CheckContrast()
        {
            foreach (var pair in new[]
            {
                ("InkPrimary", "PaperBg"), ("InkPrimary", "ReceiptSurface"), ("InkPrimary", "StubSurface"),
                ("InkMuted", "ReceiptSurface"), ("InkMuted", "StubSurface"), ("FilterActiveFg", "FilterActiveBg"),
            })
            {
                double foreground = Luminance((Color)Application.Current.FindResource(pair.Item1));
                double background = Luminance((Color)Application.Current.FindResource(pair.Item2));
                double ratio = (Math.Max(foreground, background) + 0.05) / (Math.Min(foreground, background) + 0.05);
                Require(ratio >= 4.5, "Contrast below 4.5:1 for " + pair);
            }
        }

        private static double Luminance(Color color) =>
            0.2126 * Linear(color.R) + 0.7152 * Linear(color.G) + 0.0722 * Linear(color.B);

        private static double Linear(byte value)
        {
            double normalized = value / 255.0;
            return normalized <= 0.04045 ? normalized / 12.92 : Math.Pow((normalized + 0.055) / 1.055, 2.4);
        }

        private static void Require(bool condition, string message)
        {
            if (!condition)
            {
                throw new InvalidOperationException(message);
            }
        }
    }
}
