namespace ScreenSync.Core;

public enum RacingGame { Auto, AssettoCorsa, Competizione, AssettoCorsaEvo }
public enum RaceFlag { None, Blue, Yellow, Black, White, Chequered, Penalty, Green, Orange, Red }

public sealed record TelemetryFrame(RacingGame Game, string Car, int Rpm, int MaxRpm, int Gear,
    bool Live, RaceFlag DriverFlag = RaceFlag.None, RaceFlag GlobalFlag = RaceFlag.None, int YellowSectors = 0);

public sealed record RpmProfile
{
    public double FillStartPercent { get; init; } = 60;
    public double ShiftPercent { get; init; } = 95;
    public int ShiftRpm { get; init; }
    public int TopGear { get; init; } = 6;
    public Dictionary<int, int> GearShiftRpm { get; init; } = [];
    public RpmProfile Normalize() => this with
    {
        FillStartPercent = double.IsFinite(FillStartPercent) ? Math.Clamp(FillStartPercent, 0, 99) : 60,
        ShiftPercent = double.IsFinite(ShiftPercent) ? Math.Clamp(ShiftPercent, 1, 100) : 95,
        TopGear = Math.Clamp(TopGear, 1, 10),
        ShiftRpm = Math.Clamp(ShiftRpm, 0, 30000),
        GearShiftRpm = (GearShiftRpm ?? []).Where(p => p.Key is >= 1 and <= 10 && p.Value is >= 500 and <= 30000).ToDictionary()
    };
}

public sealed record GameIntegrationSettings
{
    public string Host { get; init; } = "";
    public RacingGame Game { get; init; }
    public bool AutoStart { get; init; }
    public int RpmBrightness { get; init; } = 20;
    public int FlagBrightness { get; init; } = 20;
    public int RpmPercent { get; init; } = 50;
    public bool SwapSides { get; init; }
    public bool Reverse { get; init; }
    public bool CenterOut { get; init; } = true;
    public bool FlashShift { get; init; } = true;
    public Dictionary<string, RpmProfile> Profiles { get; init; } = [];
    public static string ProfileKey(RacingGame game, string car) => $"{game}:{car}";
    public RpmProfile Profile(TelemetryFrame frame) => Profiles.GetValueOrDefault(ProfileKey(frame.Game, frame.Car)) ?? new();
    public GameIntegrationSettings Normalize() => this with
    {
        Host = Host?.Trim() ?? "", Game = Enum.IsDefined(Game) ? Game : RacingGame.Auto,
        RpmBrightness = Math.Clamp(RpmBrightness, 0, 100), FlagBrightness = Math.Clamp(FlagBrightness, 0, 100),
        RpmPercent = Math.Clamp(RpmPercent, 10, 90),
        Profiles = (Profiles ?? []).Where(p => p.Value is not null).ToDictionary(p => p.Key, p => p.Value.Normalize())
    };
}

public static class TelemetryRenderer
{
    public static RaceFlag Flag(TelemetryFrame frame) => frame.GlobalFlag == RaceFlag.Red ? RaceFlag.Red
        : frame.DriverFlag != RaceFlag.None ? frame.DriverFlag : frame.GlobalFlag;

    public static int ShiftRpm(TelemetryFrame frame, RpmProfile profile) =>
        profile.GearShiftRpm.TryGetValue(frame.Gear, out int gearRpm) ? gearRpm :
        profile.ShiftRpm > 0 ? profile.ShiftRpm : (int)(frame.MaxRpm * profile.ShiftPercent / 100);

    public static void Render(TelemetryFrame frame, GameIntegrationSettings settings, Span<Rgb> leds, double seconds)
    {
        leds.Clear();
        if (!frame.Live || leds.Length < 2) return;
        int rpmCount = Math.Clamp((int)Math.Round(leds.Length * settings.RpmPercent / 100.0), 1, leds.Length - 1);
        int flagCount = leds.Length - rpmCount;
        int rpmStart = settings.SwapSides ? flagCount : 0;
        int flagStart = settings.SwapSides ? 0 : rpmCount;
        var profile = settings.Profile(frame);
        int shift = ShiftRpm(frame, profile);
        if (frame.MaxRpm is >= 500 and <= 30000 && shift > 0)
        {
            double start = Math.Min(frame.MaxRpm * profile.FillStartPercent / 100, shift * .95);
            double progress = Math.Clamp((frame.Rpm - start) / Math.Max(1, shift - start), 0, 1);
            bool flash = settings.FlashShift && frame.Gear > 0 && frame.Gear < profile.TopGear && frame.Rpm >= shift;
            var color = progress < .6 ? new Rgb(0, 255, 40) : progress < .85 ? new Rgb(255, 180, 0) : new Rgb(255, 0, 0);
            // A gentle 2 Hz brightness pulse; never override the independent brightness cap.
            double brightness = settings.RpmBrightness / 100.0 * (flash ? .65 + .35 * Math.Cos(seconds * Math.PI * 4) : 1);
            for (int i = 0; i < rpmCount; i++)
            {
                double distance = settings.CenterOut ? Math.Abs((i + .5) * 2 / rpmCount - 1) : (i + .5) / rpmCount;
                if (distance < progress) Write(leds, rpmStart + i, Scale(color, brightness), settings.Reverse);
            }
        }
        RaceFlag flag = Flag(frame);
        for (int i = 0; i < flagCount; i++)
        {
            var color = flag switch
            {
                RaceFlag.Blue => new Rgb(0, 70, 255), RaceFlag.Yellow => new Rgb(255, 180, 0),
                RaceFlag.White => new Rgb(255, 255, 255), RaceFlag.Green => new Rgb(0, 255, 30),
                RaceFlag.Red => new Rgb(255, 0, 0), RaceFlag.Penalty => new Rgb(180, 0, 255),
                RaceFlag.Orange => Math.Abs((i + .5) / flagCount - .5) > .12 ? new Rgb(255, 90, 0) : default,
                RaceFlag.Black => i == flagCount / 2 ? new Rgb(100, 100, 100) : default,
                RaceFlag.Chequered => i % 2 == 0 ? new Rgb(255, 255, 255) : default,
                _ => default
            };
            double brightness = settings.FlagBrightness / 100.0;
            if (flag == RaceFlag.None && (frame.YellowSectors & (1 << Math.Min(2, i * 3 / flagCount))) != 0)
            { color = new(255, 180, 0); brightness *= .35; }
            Write(leds, flagStart + i, Scale(color, brightness), settings.Reverse);
        }
    }
    private static Rgb Scale(Rgb color, double brightness) => new((byte)Math.Round(color.R * brightness), (byte)Math.Round(color.G * brightness), (byte)Math.Round(color.B * brightness));
    private static void Write(Span<Rgb> leds, int index, Rgb color, bool reverse) => leds[reverse ? leds.Length - 1 - index : index] = color;
}
