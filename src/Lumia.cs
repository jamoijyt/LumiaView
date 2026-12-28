using System.Text.RegularExpressions;

namespace LumiaView;

/// <summary>How a phone gets Windows 10 Mobile.</summary>
internal enum Windows10
{
    /// <summary>Sold with it.</summary>
    BuiltIn,
    /// <summary>On Microsoft's upgrade list.</summary>
    Upgrade,
    /// <summary>Not on the list, but Microsoft's cable updater (or the preview program) installs it.</summary>
    Unofficial,
}

/// <summary>A Lumia that can run Windows 10 Mobile.</summary>
/// <remarks>
/// Only used to describe phones and to simulate them. Pictures and touches always go by the sizes the phone sends,
/// so a phone that isn't listed here works too.
/// </remarks>
internal sealed record Lumia(string Model, Size Screen, Windows10 Windows10)
{
    public static readonly IReadOnlyList<Lumia> All =
    [
        .. Phones(Windows10.BuiltIn, 720, 1280, "550", "650"),
        .. Phones(Windows10.BuiltIn, 1440, 2560, "950", "950 XL"),

        .. Phones(Windows10.Upgrade, 480, 800, "430", "435", "532"),
        .. Phones(Windows10.Upgrade, 480, 854, "635", "636", "638"), // the versions with 1 GB of memory
        .. Phones(Windows10.Upgrade, 540, 960, "535"),
        .. Phones(Windows10.Upgrade, 720, 1280, "540", "640", "640 XL", "730", "735", "830"),
        .. Phones(Windows10.Upgrade, 1080, 1920, "929", "930", "1520"), // the 929 is also called Icon

        .. Phones(Windows10.Unofficial, 480, 800, "520", "521", "525", "526", "620", "625", "720", "810", "820", "822"),
        .. Phones(Windows10.Unofficial, 480, 854, "530", "630"),
        .. Phones(Windows10.Unofficial, 720, 1280, "1320"),
        .. Phones(Windows10.Unofficial, 768, 1280, "920", "925", "928", "1020"),
    ];

    /// <summary>Size of the picture the phone sends over USB. The phone's own software decides this.</summary>
    public Size UsbPicture => (Screen.Width, Screen.Height) switch
    {
        (480, 800) or (768, 1280) => new(480, 800),
        (480, 854) => new(480, 854),
        _ => new(450, 800),
    };

    /// <summary>Finds a phone by its USB name, such as "Lumia 950 XL Dual SIM (RM-1116)". Null if it isn't listed.</summary>
    public static Lumia? Find(string name)
    {
        var m = Regex.Match(name, @"\bLumia\s+(\d{3,4}|Icon)\b(\s*XL\b)?", RegexOptions.IgnoreCase);
        if (!m.Success) return null;
        string model = m.Groups[1].Value.Equals("Icon", StringComparison.OrdinalIgnoreCase) ? "929" : m.Groups[1].Value;
        if (m.Groups[2].Success) model += " XL";
        return All.FirstOrDefault(p => p.Model == model);
    }

    private static IEnumerable<Lumia> Phones(Windows10 how, int width, int height, params string[] models) =>
        models.Select(m => new Lumia(m, new Size(width, height), how));
}
