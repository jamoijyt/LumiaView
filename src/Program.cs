namespace LumiaView;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        ApplicationConfiguration.Initialize();
        int demo = Array.IndexOf(args, "--demo");
        // "--demo 640 XL" simulates that phone; without a model it is a Lumia 950.
        IPhoneFinder finder = demo >= 0
            ? new FakePhone(Lumia.Find("Lumia " + string.Join(' ', args.Skip(demo + 1)))) { AcceptDelay = 1500 }
            : new UsbPhoneFinder();
        Application.Run(new MainForm(finder));
    }
}
