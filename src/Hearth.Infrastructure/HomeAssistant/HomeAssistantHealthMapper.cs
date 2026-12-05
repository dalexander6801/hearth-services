using System.Collections.Immutable;
using System.Globalization;
using System.Text.Json;
using Hearth.Domain;

namespace Hearth.Infrastructure.HomeAssistant;

/// <summary>One person's Apple Health as Home Assistant holds it at one moment.</summary>
/// <param name="States">Their entities by metric id (<c>step_count</c>), for the week's units and today's figures.</param>
/// <param name="SyncedAt">When the phone last changed any of their readings; null when it never sent any.</param>
internal sealed record AppleHealthReading(
    HealthActivity Activity,
    HealthHeart Heart,
    HealthSleep Sleep,
    HealthNutrition Nutrition,
    HealthMobility Mobility,
    HealthBody Body,
    IReadOnlyList<HealthReading> Other,
    ImmutableDictionary<string, HaState> States,
    DateTimeOffset? SyncedAt)
{
    public bool Found => SyncedAt is not null;

    /// <summary>The person with these readings and <paramref name="week"/>; their workouts and settings untouched.</summary>
    public HealthPerson ApplyTo(HealthPerson person, IReadOnlyList<HealthDay> week) => person with
    {
        Activity = Activity,
        Heart = Heart,
        Sleep = Sleep,
        Nutrition = Nutrition,
        Mobility = Mobility,
        Body = Body,
        Other = Other,
        Week = week,
        HealthSyncedAt = SyncedAt,
    };
}

/// <summary>
/// Apple Health, as the Health Auto Export app files it in Home Assistant: one entity per metric, named
/// <c>hae.&lt;automation&gt;_&lt;metric&gt;</c> (metric ids are the snake case of Apple's names, components of one
/// metric such as sleep stages or the heart rate's minimum get a suffix), whose state is the latest figure for the
/// day with its unit in <c>unit_of_measurement</c>. A day's totals (activity, food) only grow during the day and
/// start again the next, so a total last changed on an earlier day is not today's. The rest are measurements that
/// stand for a while: the heart and walking for a week, sleep for a day, weight until the next weighing.
/// </summary>
internal static class HomeAssistantHealthMapper
{
    // Activity: today's totals.
    internal const string Steps = "step_count";
    internal const string ActiveEnergy = "active_energy";
    internal const string BasalEnergy = "basal_energy_burned";
    internal const string Exercise = "apple_exercise_time";
    internal const string MoveTime = "apple_move_time";
    internal const string StandHours = "apple_stand_hour";
    internal const string StandTime = "apple_stand_time";
    internal const string Distance = "walking_running_distance";
    internal const string Cycling = "cycling_distance";
    internal const string Swimming = "swimming_distance";
    internal const string Flights = "flights_climbed";
    internal const string Daylight = "time_in_daylight";

    // Heart and breathing.
    internal const string RestingHeartRate = "resting_heart_rate";
    internal const string HeartRateAverage = "heart_rate_avg";
    internal const string HeartRateLowest = "heart_rate_min";
    internal const string HeartRateHighest = "heart_rate_max";
    internal const string WalkingHeartRate = "walking_heart_rate_average";
    internal const string Variability = "heart_rate_variability";
    internal const string RespiratoryRate = "respiratory_rate";
    internal const string BloodOxygen = "blood_oxygen_saturation";

    // Sleep, by stage.
    internal const string SleepTotal = "sleep_analysis_totalsleep";
    internal const string SleepCore = "sleep_analysis_core";
    internal const string SleepDeep = "sleep_analysis_deep";
    internal const string SleepRem = "sleep_analysis_rem";
    internal const string SleepAwake = "sleep_analysis_awake";
    internal const string SleepInBed = "sleep_analysis_inbed";
    internal const string SleepAsleep = "sleep_analysis_asleep";

    // Food: today's totals.
    internal const string DietaryEnergy = "dietary_energy";
    internal const string Protein = "protein";
    internal const string Carbs = "carbohydrates";
    internal const string Fat = "total_fat";
    internal const string SaturatedFat = "saturated_fat";
    internal const string Fiber = "fiber";
    internal const string Sugar = "dietary_sugar";
    internal const string Sodium = "sodium";
    internal const string Cholesterol = "cholesterol";
    internal const string Water = "dietary_water";
    internal const string Caffeine = "caffeine";
    internal const string Alcohol = "alcohol_consumption";

    // Walking and hearing.
    internal const string WalkingSpeed = "walking_speed";
    internal const string StepLength = "walking_step_length";
    internal const string Asymmetry = "walking_asymmetry_percentage";
    internal const string DoubleSupport = "walking_double_support_percentage";
    internal const string StairUp = "stair_speed_up";
    internal const string StairDown = "stair_speed_down";
    internal const string SixMinuteWalk = "six_minute_walking_test_distance";
    internal const string HeadphoneAudio = "headphone_audio_exposure";
    internal const string PhysicalEffort = "physical_effort";

    // Body.
    internal const string Weight = "weight_body_mass";
    internal const string BodyFat = "body_fat_percentage";
    internal const string BodyMassIndex = "body_mass_index";

    /// <summary>Vitamins, minerals and the finer fats, by id, with the names the panel shows, in its order.</summary>
    internal static readonly ImmutableArray<(string Id, string Name)> Micronutrients =
    [
        ("vitamin_a", "Vitamin A"), ("vitamin_b6", "Vitamin B6"), ("vitamin_b12", "Vitamin B12"), ("vitamin_c", "Vitamin C"),
        ("vitamin_d", "Vitamin D"), ("vitamin_e", "Vitamin E"), ("vitamin_k", "Vitamin K"), ("thiamin", "Thiamin"),
        ("riboflavin", "Riboflavin"), ("niacin", "Niacin"), ("folate", "Folate"), ("biotin", "Biotin"),
        ("pantothenic_acid", "Pantothenic acid"), ("calcium", "Calcium"), ("iron", "Iron"), ("magnesium", "Magnesium"),
        ("phosphorus", "Phosphorus"), ("potassium", "Potassium"), ("zinc", "Zinc"), ("copper", "Copper"),
        ("manganese", "Manganese"), ("selenium", "Selenium"), ("chromium", "Chromium"), ("molybdenum", "Molybdenum"),
        ("iodine", "Iodine"), ("chloride", "Chloride"), ("monounsaturated_fat", "Monounsaturated fat"),
        ("polyunsaturated_fat", "Polyunsaturated fat"),
    ];

    /// <summary>The metrics each day of the week is drawn from, read from Home Assistant's history.</summary>
    internal static readonly ImmutableArray<string> WeekMetrics =
        [Steps, Exercise, ActiveEnergy, StandHours, SleepTotal, RestingHeartRate, Variability, DietaryEnergy, Weight];

    /// <summary>The unit each of <see cref="WeekMetrics"/> is kept in for the week.</summary>
    internal static readonly ImmutableDictionary<string, string> WeekUnits = new Dictionary<string, string>
    {
        [Steps] = "count",
        [Exercise] = "min",
        [ActiveEnergy] = "kcal",
        [StandHours] = "count",
        [SleepTotal] = "hr",
        [RestingHeartRate] = "count/min",
        [Variability] = "ms",
        [DietaryEnergy] = "kcal",
        [Weight] = "lb",
    }.ToImmutableDictionary(StringComparer.Ordinal);

    /// <summary>Every metric with a place of its own; anything else the phone sends goes under Other.</summary>
    private static readonly ImmutableHashSet<string> Placed =
    [
        Steps, ActiveEnergy, BasalEnergy, Exercise, MoveTime, StandHours, StandTime, Distance, Cycling, Swimming, Flights, Daylight,
        RestingHeartRate, HeartRateAverage, HeartRateLowest, HeartRateHighest, WalkingHeartRate, Variability, RespiratoryRate, BloodOxygen,
        SleepTotal, SleepCore, SleepDeep, SleepRem, SleepAwake, SleepInBed, SleepAsleep,
        DietaryEnergy, Protein, Carbs, Fat, SaturatedFat, Fiber, Sugar, Sodium, Cholesterol, Water, Caffeine, Alcohol,
        WalkingSpeed, StepLength, Asymmetry, DoubleSupport, StairUp, StairDown, SixMinuteWalk, HeadphoneAudio, PhysicalEffort,
        Weight, BodyFat, BodyMassIndex,
        .. Micronutrients.Select(m => m.Id),
    ];

    /// <summary>How long a measurement stands, in days counting today.</summary>
    private const int MeasurementDays = 7;

    private const int SleepDays = 2;

    /// <summary>
    /// The start of a person's entity ids, from the automation's name in Health Auto Export: lower case, without
    /// spaces, so "Health Metrics" gives <c>hae.healthmetrics_</c>.
    /// </summary>
    public static string Prefix(string automation) =>
        "hae." + string.Concat(automation.Trim().Where(c => char.IsAsciiLetterOrDigit(c) || c == '_').Select(char.ToLowerInvariant)) + "_";

    public static AppleHealthReading Read(HaSnapshot snapshot, string prefix, DateOnly today, TimeZoneInfo zone)
    {
        var states = snapshot.States
            .Where(entry => entry.Key.StartsWith(prefix, StringComparison.Ordinal) && entry.Key.Length > prefix.Length)
            .ToImmutableDictionary(entry => entry.Key[prefix.Length..], entry => entry.Value, StringComparer.Ordinal);

        HaState? Of(string metric) => states.GetValueOrDefault(metric);
        bool Since(HaState state, int days) => LocalDate(state.LastUpdated, zone) > today.AddDays(-days);
        double? Value(string metric, string unit, int? days)
        {
            var state = Of(metric);
            return state is null || (days is { } d && !Since(state, d)) ? null : Convert(Number(state), Unit(state), unit);
        }

        double? Total(string metric, string unit) => Value(metric, unit, 1);
        double? Measured(string metric, string unit) => Value(metric, unit, MeasurementDays);
        double? Slept(string metric) => Value(metric, "hr", SleepDays);
        DateTimeOffset? Updated(IEnumerable<string> metrics, int days) =>
            metrics.Select(Of).OfType<HaState>().Where(s => s.IsAvailable && Since(s, days)).Select(s => (DateTimeOffset?)s.LastUpdated).Max();

        var activity = new HealthActivity(
            Steps: Whole(Total(Steps, "count")),
            ActiveCalories: Whole(Total(ActiveEnergy, "kcal")),
            RestingCalories: Whole(Total(BasalEnergy, "kcal")),
            ExerciseMinutes: Whole(Total(Exercise, "min")),
            MoveMinutes: Whole(Total(MoveTime, "min")),
            StandHours: Whole(Total(StandHours, "count")),
            StandMinutes: Whole(Total(StandTime, "min")),
            DistanceMiles: Round(Total(Distance, "mi"), 2),
            CyclingMiles: Round(Total(Cycling, "mi"), 2),
            SwimmingYards: Whole(Total(Swimming, "yd")),
            FlightsClimbed: Whole(Total(Flights, "count")),
            DaylightMinutes: Whole(Total(Daylight, "min")));

        string[] heartMetrics = [RestingHeartRate, HeartRateAverage, HeartRateLowest, HeartRateHighest, WalkingHeartRate, Variability, RespiratoryRate, BloodOxygen];
        var heart = new HealthHeart(
            Resting: Whole(Measured(RestingHeartRate, "count/min")),
            Average: Whole(Measured(HeartRateAverage, "count/min")),
            Lowest: Whole(Measured(HeartRateLowest, "count/min")),
            Highest: Whole(Measured(HeartRateHighest, "count/min")),
            Walking: Whole(Measured(WalkingHeartRate, "count/min")),
            VariabilityMs: Whole(Measured(Variability, "ms")),
            RespiratoryRate: Round(Measured(RespiratoryRate, "count/min"), 1),
            BloodOxygenPercent: Whole(Percent(Measured(BloodOxygen, "%"))),
            UpdatedAt: Updated(heartMetrics, MeasurementDays));

        string[] sleepMetrics = [SleepTotal, SleepCore, SleepDeep, SleepRem, SleepAwake, SleepInBed, SleepAsleep];
        var total = Slept(SleepTotal) is > 0 and var t ? t : Slept(SleepAsleep);
        var sleep = new HealthSleep(
            TotalHours: Round(total, 2),
            CoreHours: Round(Slept(SleepCore), 2),
            DeepHours: Round(Slept(SleepDeep), 2),
            RemHours: Round(Slept(SleepRem), 2),
            AwakeHours: Round(Slept(SleepAwake), 2),
            InBedHours: Round(Slept(SleepInBed), 2),
            UpdatedAt: Updated(sleepMetrics, SleepDays));

        var micronutrients = Micronutrients
            .Select(m => (m.Id, m.Name, State: Of(m.Id), Value: Total(m.Id, "")))
            .Where(m => m.State is not null && m.Value is not null)
            .Select(m => new HealthReading(m.Id, m.Name, Round(m.Value, m.Value < 1 ? 2 : 1)!.Value, Unit(m.State) ?? "", m.State!.LastUpdated))
            .ToList();
        var nutrition = new HealthNutrition(
            Calories: Whole(Total(DietaryEnergy, "kcal")),
            ProteinG: Round(Total(Protein, "g"), 1),
            CarbsG: Round(Total(Carbs, "g"), 1),
            FatG: Round(Total(Fat, "g"), 1),
            SaturatedFatG: Round(Total(SaturatedFat, "g"), 1),
            FiberG: Round(Total(Fiber, "g"), 1),
            SugarG: Round(Total(Sugar, "g"), 1),
            SodiumMg: Round(Total(Sodium, "mg"), 0),
            CholesterolMg: Round(Total(Cholesterol, "mg"), 0),
            WaterFlOz: Round(Total(Water, "fl_oz_us"), 1),
            CaffeineMg: Round(Total(Caffeine, "mg"), 0),
            AlcoholDrinks: Round(Total(Alcohol, "count"), 1),
            Micronutrients: micronutrients);

        string[] mobilityMetrics = [WalkingSpeed, StepLength, Asymmetry, DoubleSupport, StairUp, StairDown, SixMinuteWalk, HeadphoneAudio, PhysicalEffort];
        var mobility = new HealthMobility(
            WalkingSpeedMph: Round(Measured(WalkingSpeed, "mi/hr"), 1),
            StepLengthIn: Round(Measured(StepLength, "in"), 1),
            AsymmetryPercent: Round(Measured(Asymmetry, "%"), 1),
            DoubleSupportPercent: Round(Measured(DoubleSupport, "%"), 1),
            StairUpFtPerSec: Round(Measured(StairUp, "ft/s"), 2),
            StairDownFtPerSec: Round(Measured(StairDown, "ft/s"), 2),
            SixMinuteWalkFeet: Whole(Measured(SixMinuteWalk, "ft")),
            HeadphoneAudioDb: Round(Measured(HeadphoneAudio, "dBASPL"), 1),
            PhysicalEffortMets: Round(Measured(PhysicalEffort, "kcal/hr·kg"), 1),
            UpdatedAt: Updated(mobilityMetrics, MeasurementDays));

        var weight = Of(Weight) is { IsAvailable: true } weighed ? weighed : null;
        var body = new HealthBody(
            WeightLb: Round(Value(Weight, "lb", null), 1),
            WeighedAt: weight is null ? null : weight.LastUpdated,
            BodyFatPercent: Round(Percent(Value(BodyFat, "%", null)), 1),
            BodyMassIndex: Round(Value(BodyMassIndex, "count", null), 1));

        var other = states
            .Where(entry => !Placed.Contains(entry.Key) && Since(entry.Value, MeasurementDays) && Number(entry.Value) is not null)
            .Select(entry => new HealthReading(entry.Key, Readable(entry.Key), Round(Number(entry.Value), 2)!.Value, Unit(entry.Value) ?? "", entry.Value.LastUpdated))
            .OrderBy(reading => reading.Name, StringComparer.Ordinal)
            .ToList();

        var synced = states.Count == 0 ? (DateTimeOffset?)null : states.Values.Max(state => state.LastUpdated);
        return new AppleHealthReading(activity, heart, sleep, nutrition, mobility, body, other, states, synced);
    }

    /// <summary>
    /// Each day's figure for each of <see cref="WeekMetrics"/>: the last the phone sent that day. Not a total's highest:
    /// Home Assistant keeps only when a value arrived, not the day it was for, so when Health Auto Export catches up on
    /// several days at once (its first sync, or an export by hand) they all land on that day, oldest first, ending
    /// with the day itself. A day's total only grows, so its last is its highest otherwise.
    /// from Home Assistant's answer to <c>history/history_during_period</c> with <c>minimal_response</c>:
    /// <c>{"hae.x_step_count": [{"s": "812", "lu": 1796447578.16}]}</c>.
    /// </summary>
    public static ImmutableDictionary<(string Metric, DateOnly Date), double> DailyValues(JsonElement history, string prefix, TimeZoneInfo zone)
    {
        var days = new Dictionary<(string Metric, DateOnly Date), (double Value, double At)>();
        if (history.ValueKind == JsonValueKind.Object)
        {
            foreach (var metric in WeekMetrics)
            {
                if (!history.TryGetProperty(prefix + metric, out var rows) || rows.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                foreach (var row in rows.EnumerateArray())
                {
                    if (row.ValueKind != JsonValueKind.Object
                        || !row.TryGetProperty("s", out var state) || state.ValueKind != JsonValueKind.String
                        || Number(state.GetString()) is not { } value
                        || !row.TryGetProperty("lu", out var updated) || !updated.TryGetDouble(out var seconds))
                    {
                        continue;
                    }

                    var key = (metric, LocalDate(DateTimeOffset.FromUnixTimeMilliseconds((long)(seconds * 1000)), zone));
                    days[key] = !days.TryGetValue(key, out var known) || seconds >= known.At ? (value, seconds) : known;
                }
            }
        }

        return days.ToImmutableDictionary(entry => entry.Key, entry => entry.Value.Value);
    }

    /// <summary>
    /// The seven days to <paramref name="today"/>, oldest first. Today takes what the phone last sent Home Assistant
    /// today, which the history may not have yet. Any other day takes the phone's own figure for it from
    /// <paramref name="dated"/> (in <see cref="WeekUnits"/>) when it posted one, since Home Assistant's history only
    /// knows when a reading arrived; otherwise the history's.
    /// </summary>
    public static IReadOnlyList<HealthDay> Week(
        IReadOnlyDictionary<(string Metric, DateOnly Date), double> days,
        IReadOnlyDictionary<(string Metric, DateOnly Date), double> dated,
        DateOnly today,
        TimeZoneInfo zone,
        AppleHealthReading live)
    {
        ArgumentNullException.ThrowIfNull(days);
        ArgumentNullException.ThrowIfNull(dated);
        ArgumentNullException.ThrowIfNull(live);
        return [.. Enumerable.Range(0, 7).Select(offset => today.AddDays(offset - 6)).Select(date =>
        {
            double? Of(string metric, string unit)
            {
                var state = live.States.GetValueOrDefault(metric);
                if (date == today && state is not null && LocalDate(state.LastUpdated, zone) == today && Number(state) is { } now)
                {
                    return Convert(now, Unit(state), unit);
                }

                if (dated.TryGetValue((metric, date), out var posted))
                {
                    return posted;
                }

                return Convert(days.TryGetValue((metric, date), out var value) ? value : null, state is null ? null : Unit(state), unit);
            }

            return new HealthDay(
                date,
                Steps: Whole(Of(Steps, "count")),
                ExerciseMinutes: Whole(Of(Exercise, "min")),
                ActiveCalories: Whole(Of(ActiveEnergy, "kcal")),
                StandHours: Whole(Of(StandHours, "count")),
                SleepHours: Round(Of(SleepTotal, "hr"), 2),
                RestingHeartRate: Whole(Of(RestingHeartRate, "count/min")),
                VariabilityMs: Whole(Of(Variability, "ms")),
                CaloriesEaten: Whole(Of(DietaryEnergy, "kcal")),
                WeightLb: Round(Of(Weight, "lb"), 1));
        })];
    }

    internal static DateOnly LocalDate(DateTimeOffset instant, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);

    /// <summary>"blood_alcohol_content" as "Blood alcohol content".</summary>
    internal static string Readable(string metric)
    {
        var words = metric.Replace('_', ' ').Trim();
        return words.Length == 0 ? metric : char.ToUpperInvariant(words[0]) + words[1..];
    }

    /// <summary>
    /// <paramref name="value"/>, sent in <paramref name="unit"/>, in the unit the panel shows (<paramref name="target"/>,
    /// named as Apple Health names it). A unit it doesn't know, or none, is taken to be the target already: a phone set
    /// to US units sends those.
    /// </summary>
    internal static double? Convert(double? value, string? unit, string target)
    {
        if (value is not { } v || string.IsNullOrWhiteSpace(unit) || string.Equals(unit, target, StringComparison.OrdinalIgnoreCase))
        {
            return value;
        }

        return Factors.TryGetValue((target, unit.Trim()), out var factor) ? v * factor : v;
    }

    // To the panel's unit (first) from another (second): multiply by the factor.
    private static readonly ImmutableDictionary<(string Target, string From), double> Factors = new Dictionary<(string, string), double>
    {
        [("kcal", "kJ")] = 1 / 4.184,
        [("kcal", "Cal")] = 1,
        [("mi", "km")] = 0.621371,
        [("mi", "m")] = 1 / 1609.344,
        [("mi", "yd")] = 1 / 1760.0,
        [("yd", "m")] = 1.093613,
        [("yd", "km")] = 1093.613,
        [("yd", "mi")] = 1760,
        [("ft", "m")] = 3.28084,
        [("ft", "yd")] = 3,
        [("ft", "km")] = 3280.84,
        [("ft", "mi")] = 5280,
        [("in", "cm")] = 0.393701,
        [("in", "m")] = 39.3701,
        [("in", "ft")] = 12,
        [("lb", "kg")] = 2.20462,
        [("lb", "g")] = 1 / 453.592,
        [("lb", "lbs")] = 1,
        [("min", "s")] = 1 / 60.0,
        [("min", "sec")] = 1 / 60.0,
        [("min", "hr")] = 60,
        [("min", "h")] = 60,
        [("hr", "min")] = 1 / 60.0,
        [("hr", "h")] = 1,
        [("hr", "s")] = 1 / 3600.0,
        [("ft/s", "m/s")] = 3.28084,
        [("mi/hr", "km/hr")] = 0.621371,
        [("mi/hr", "km/h")] = 0.621371,
        [("mi/hr", "m/s")] = 2.236936,
        [("mi/hr", "mph")] = 1,
        [("fl_oz_us", "mL")] = 1 / 29.5735,
        [("fl_oz_us", "ml")] = 1 / 29.5735,
        [("fl_oz_us", "L")] = 33.814,
        [("mg", "g")] = 1000,
        [("mg", "mcg")] = 0.001,
        [("g", "mg")] = 0.001,
        [("g", "kg")] = 1000,
    }.ToImmutableDictionary();

    // Health Auto Export uses unit_of_measurement; the others are kept in case it changes.
    private static readonly string[] UnitAttributes = ["unit_of_measurement", "unit", "units"];

    private static double? Number(HaState state) => state.IsAvailable ? Number(state.State) : null;

    private static double? Number(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) && double.IsFinite(value) && value >= 0 ? value : null;

    private static string? Unit(HaState? state) =>
        state is null ? null : UnitAttributes.Select(state.Attribute).FirstOrDefault(unit => !string.IsNullOrWhiteSpace(unit))?.Trim();

    /// <summary>A share sent as a fraction (0.97) as a percentage (97).</summary>
    private static double? Percent(double? value) => value is > 0 and <= 1 ? value * 100 : value;

    private static int? Whole(double? value) => value is { } v ? (int)Math.Round(v, MidpointRounding.AwayFromZero) : null;

    private static double? Round(double? value, int digits) => value is { } v ? Math.Round(v, digits, MidpointRounding.AwayFromZero) : null;
}
