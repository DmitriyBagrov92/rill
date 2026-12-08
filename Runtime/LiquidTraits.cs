namespace Rill
{
    /// <summary>
    /// How one type of liquid behaves beyond its flow rate (<see cref="LiquidField.SetTraits"/>). The defaults are the
    /// behaviour every liquid had before there were traits: it soaks into soil, rain adds to it, and only water dries off.
    /// </summary>
    public struct LiquidTraits
    {
        /// <summary>Soaks into floors that take liquid (soil, spoil, turf: <see cref="LiquidSpans.Kind"/>).</summary>
        public bool Soaks;

        /// <summary>Rain falling on it adds to it (otherwise the rain landing on it is lost).</summary>
        public bool TakesRain;

        /// <summary>A thin film of it under a clear sky dries off (<see cref="LiquidTuning.Evaporation"/>).</summary>
        public bool Evaporates;

        /// <summary>
        /// A yield depth (m): this much of it clings to the ground and does not flow, whatever the slope; only what lies
        /// over it runs. A film thinner than this holds on a wall. 0 = runs like water.
        /// </summary>
        public float StickDepth;

        /// <summary>
        /// Sets (s) this long after it was poured: then it leaves the field and is reported in
        /// <see cref="LiquidField.Cured"/> for the host to turn into something solid. Its age travels with it as it runs, and
        /// liquids of different ages mix it by volume (a fresh portion poured onto a layer makes it younger by its share).
        /// Ground rebuilt under it keeps its age (one per column, by volume); the age is not saved — a loaded field starts it
        /// again. 0 = never.
        /// </summary>
        public float CureSeconds;

        /// <summary>The behaviour before traits: soaks, takes rain, dries off if it is the water.</summary>
        public static LiquidTraits Default(bool isWater) => new LiquidTraits { Soaks = true, TakesRain = true, Evaporates = isWater };
    }

    /// <summary>Liquid that set in the last <see cref="LiquidField.Step"/> (<see cref="LiquidTraits.CureSeconds"/>).</summary>
    public struct LiquidCured
    {
        /// <summary>Column index (<see cref="LiquidField.Column"/>).</summary>
        public int Column;

        /// <summary>The floor it lay on (m, grid-local).</summary>
        public float Floor;

        /// <summary>How much of it (m³).</summary>
        public float Volume;

        /// <summary>Its type.</summary>
        public byte Type;
    }

    /// <summary>Traits as the jobs read them (one per type, index = type − 1).</summary>
    public struct LiquidTraitsData
    {
        public byte Soaks, TakesRain, Evaporates;
        public float StickDepth, CureSeconds;

        public static LiquidTraitsData From(LiquidTraits t) => new LiquidTraitsData
        {
            Soaks = (byte)(t.Soaks ? 1 : 0), TakesRain = (byte)(t.TakesRain ? 1 : 0), Evaporates = (byte)(t.Evaporates ? 1 : 0),
            StickDepth = t.StickDepth > 0f ? t.StickDepth : 0f, CureSeconds = t.CureSeconds > 0f ? t.CureSeconds : 0f,
        };
    }
}
