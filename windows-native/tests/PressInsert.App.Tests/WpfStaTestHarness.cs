using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Xunit;

namespace PressInsert.App.Tests;

[CollectionDefinition("WpfSta", DisableParallelization = true)]
public sealed class WpfStaCollectionDefinition : ICollectionFixture<WpfStaTestHost>
{
}

/// <summary>
/// Hosts a single dedicated STA WPF Dispatcher thread and <see cref="Application"/> instance
/// shared across all tests in the <c>WpfSta</c> collection so WPF resources, pack URIs,
/// and <see cref="RenderTargetBitmap"/> work deterministically in CI and headless desktops.
/// </summary>
public sealed class WpfStaTestHost : IDisposable
{
    private readonly Thread _staThread;
    private readonly ManualResetEventSlim _ready = new(false);
    private Dispatcher? _dispatcher;
    private Exception? _startupError;
    private bool _disposed;

    public WpfStaTestHost()
    {
        _staThread = new Thread(RunStaLoop)
        {
            IsBackground = true,
            Name = "PressInsert-WpfTest-STA",
        };
        _staThread.SetApartmentState(ApartmentState.STA);
        _staThread.Start();
        _ready.Wait(TimeSpan.FromSeconds(15));

        if (_startupError is not null)
        {
            throw new InvalidOperationException("Failed to initialize WPF STA test host.", _startupError);
        }
        if (_dispatcher is null)
        {
            throw new InvalidOperationException("WPF STA dispatcher did not initialize in time.");
        }
    }

    public Dispatcher Dispatcher => _dispatcher ?? throw new ObjectDisposedException(nameof(WpfStaTestHost));

    public void Run(Action action)
    {
        Exception? caught = null;
        Dispatcher.Invoke(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });

        if (caught is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(caught).Throw();
        }
    }

    public Task RunAsync(Func<Task> asyncAction)
    {
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatcher.BeginInvoke(async () =>
        {
            try
            {
                await asyncAction();
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        });
        return tcs.Task;
    }

    public static void PumpDispatcher(DispatcherPriority priority = DispatcherPriority.Background)
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            priority,
            new DispatcherOperationCallback(_ =>
            {
                frame.Continue = false;
                return null;
            }),
            null);
        Dispatcher.PushFrame(frame);
    }

    public static string CreateSamplePreviewPng(string filePath, int width = 320, int height = 220)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(filePath)!);

        var dv = new DrawingVisual();
        using (var dc = dv.RenderOpen())
        {
            var bg = new LinearGradientBrush(
                Color.FromRgb(0xD7, 0x6C, 0x42),
                Color.FromRgb(0x35, 0x25, 0x3D),
                45);
            dc.DrawRoundedRectangle(bg, null, new Rect(0, 0, width, height), 18, 18);

            // Stylized mountain/sun art so the thumbnail reads clearly on cards
            dc.DrawEllipse(new SolidColorBrush(Color.FromArgb(220, 0xFF, 0xE6, 0xCC)), null, new Point(width * 0.72, height * 0.30), 28, 28);

            var geo = new StreamGeometry();
            using (var gctx = geo.Open())
            {
                gctx.BeginFigure(new Point(0, height), true, true);
                gctx.LineTo(new Point(width * 0.32, height * 0.44), true, false);
                gctx.LineTo(new Point(width * 0.56, height * 0.72), true, false);
                gctx.LineTo(new Point(width * 0.76, height * 0.50), true, false);
                gctx.LineTo(new Point(width, height), true, false);
            }
            geo.Freeze();
            dc.DrawGeometry(new SolidColorBrush(Color.FromArgb(205, 0x1E, 0x1B, 0x26)), null, geo);
        }

        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var fs = new FileStream(filePath, FileMode.Create, FileAccess.Write, FileShare.None);
        encoder.Save(fs);
        return filePath;
    }

    private void RunStaLoop()
    {
        try
        {
            _dispatcher = Dispatcher.CurrentDispatcher;

            if (Application.Current is null)
            {
                var app = new Application
                {
                    ShutdownMode = ShutdownMode.OnExplicitShutdown,
                };
                LoadDefaultPressInsertResources(app);
            }
            else
            {
                LoadDefaultPressInsertResources(Application.Current);
            }
        }
        catch (Exception ex)
        {
            _startupError = ex;
        }
        finally
        {
            _ready.Set();
        }

        if (_startupError is null)
        {
            Dispatcher.Run();
        }
    }

    private static void LoadDefaultPressInsertResources(Application app)
    {
        var merged = app.Resources.MergedDictionaries;
        merged.Clear();
        merged.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/PressInsert;component/Themes/Skins/Original/LightTheme.xaml", UriKind.Absolute),
        });
        merged.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/PressInsert;component/Themes/Styles.xaml", UriKind.Absolute),
        });
        merged.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/PressInsert;component/Themes/Skins/Original/SkinStyles.xaml", UriKind.Absolute),
        });
        merged.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/PressInsert;component/Localization/Strings.en.xaml", UriKind.Absolute),
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            _dispatcher?.InvokeShutdown();
            _staThread.Join(TimeSpan.FromSeconds(5));
        }
        catch
        {
            // Ignore teardown race.
        }
        _ready.Dispose();
    }
}
