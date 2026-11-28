using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace SeaOfStarsOnline.Launcher;

public partial class App : System.Windows.Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args.Length >= 2 && e.Args[0] == "--capture-ui")
        {
            CaptureOffscreen(e.Args[1]);
            Shutdown(0);
            return;
        }

        var win = new MainWindow();
        MainWindow = win;
        win.Show();
    }

    private static void CaptureOffscreen(string outDir)
    {
        Directory.CreateDirectory(outDir);
        var win = new MainWindow();
        if (win.Content is not FrameworkElement root) return;

        void RenderTo(string fileName)
        {
            root.Measure(new System.Windows.Size(win.Width, win.Height));
            root.Arrange(new Rect(0, 0, win.Width, win.Height));
            root.UpdateLayout();

            var rtb = new RenderTargetBitmap((int)win.Width, (int)win.Height, 96, 96, PixelFormats.Pbgra32);
            rtb.Render(root);
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(rtb));
            using var fs = File.Create(Path.Combine(outDir, fileName));
            enc.Save(fs);
        }

        win.SelectTab(host: true);
        RenderTo("launcher-host.png");

        win.SelectTab(host: false);
        RenderTo("launcher-join.png");
    }
}
