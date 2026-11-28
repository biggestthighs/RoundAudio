using System.Windows;
namespace RoundAudio;
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length == 5 && e.Args[0] == "--audio-route")
        {
            int result;
            try { result = PlaybackRoute.Guard(e.Args); } catch { result = 1; }
            Shutdown(result);
            return;
        }
        if (e.Args.Length == 4 && e.Args[0] == "--replay-test")
        {
            int code;
            try { code = ReplayBuffer.SelfTest(e.Args); }
            catch (Exception ex) { Console.WriteLine("FAIL " + ex); code = 1; }
            Shutdown(code);
            return;
        }
        if (e.Args.Length >= 6 && e.Args[0] == "--ai-test")
        {
            int code;
            try { code = RvcSelfTest.Run(e.Args); }
            catch (Exception ex) { Console.WriteLine("FAIL " + ex); code = 1; }
            Shutdown(code);
            return;
        }
        if (e.Args.Length == 1 && e.Args[0] == "--selftest")
        {
            Shutdown(TrackFx.SelfTest());
            return;
        }
        try { PlaybackRoute.Recover(); } catch { /* Retry when the playback device is available. */ }
        base.OnStartup(e);
        new MainWindow().Show();
    }
}
