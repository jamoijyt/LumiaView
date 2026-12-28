using System.Diagnostics;
using LumiaView;

/// <summary>Looks at what a real phone sends: "LumiaView.Tests --probe folder". Only watches, never sends touches.</summary>
internal static class Probe
{
    public static int Run(string folder)
    {
        using var link = (WinUsbLink?)new UsbPhoneFinder().Open();
        if (link == null) { Console.WriteLine("no phone"); return 1; }
        Console.WriteLine($"{link.Name}, packet size {link.PacketSize}");
        link.Control(Request.Stop);
        if (!link.Control(Request.Start)) { Console.WriteLine("refused"); return 1; }
        try
        {
            link.Control(Request.Ready);
            link.BeginRead();
            var wait = Stopwatch.StartNew();
            if (!link.ReadDone.WaitOne(45000)) { Console.WriteLine("not accepted on the phone"); return 1; }
            Console.WriteLine($"first data after {wait.ElapsedMilliseconds} ms");
            var clock = Stopwatch.StartNew();
            var gaps = new[] { new List<double>(), new List<double>() };
            var work = new List<double>();
            double last = 0;
            int repeats = 0;
            ulong before = 0;
            while (clock.Elapsed.TotalSeconds < 24)
            {
                double now = clock.Elapsed.TotalMilliseconds;
                bool readyEachFrame = (int)(now / 4000) % 2 == 0; // switches every 4 s
                var d = link.EndRead();
                ulong hash = 14695981039346656037;
                foreach (var v in System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(d)) hash = (hash ^ v) * 1099511628211;
                if (hash == before) repeats++;
                before = hash;
                gaps[readyEachFrame ? 0 : 1].Add(now - last);
                last = now;
                if (readyEachFrame) link.Control(Request.Ready);
                link.BeginRead();
                work.Add(clock.Elapsed.TotalMilliseconds - now);
                while (!link.ReadDone.WaitOne(1000) && clock.Elapsed.TotalSeconds < 24) link.Control(Request.Ready);
                if (!link.ReadDone.WaitOne(0)) break;
            }
            for (int i = 0; i < 2; i++)
            {
                var moving = gaps[i].Where(g => g < 100).Order().ToList();
                if (moving.Count < 10) { Console.WriteLine("too little movement"); continue; }
                string At(double q) => moving[(int)(moving.Count * q)].ToString("F1");
                Console.WriteLine($"{(i == 0 ? "Ready every frame" : "Ready rarely     ")}: {moving.Count} frames, gaps ms 10% {At(.1)}, 25% {At(.25)}, median {At(.5)}, 75% {At(.75)}, 90% {At(.9)}, mean {moving.Average():F1} = {1000 / moving.Average():F0} fps");
                Console.WriteLine("   gap counts by 60 Hz refreshes: " + string.Join("  ", moving.GroupBy(g => (int)Math.Round(g / 16.67)).OrderBy(g => g.Key).Select(g => $"{g.Key}:{g.Count()}")));
            }
            Console.WriteLine($"identical frames {repeats}, PC work per frame mean {work.Average():F2} ms, max {work.Max():F1} ms");
        }
        finally { link.Control(Request.Stop); }
        return 0;
    }
}
