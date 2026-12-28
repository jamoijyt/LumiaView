namespace LumiaView;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        Application.Run(new MainForm(args.Contains("--demo") ? new FakePhone { AcceptDelay = 1500 } : new UsbPhoneFinder()));
    }
}
