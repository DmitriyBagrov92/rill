using Unity.Collections;

namespace Rill
{
    /// <summary>
    /// The ground under a <see cref="LiquidField"/>: where each column's open gaps are. The field asks it; it never
    /// looks at the ground itself. A plain surface is one gap per column, open to the sky (<see cref="HeightGround"/>);
    /// ground with caves, tunnels and overhangs has several, one above another.
    /// </summary>
    public interface ILiquidGround
    {
        /// <summary>
        /// How many columns around an edited one the heights of the ground may move (a host that smooths its drawn
        /// ground): the field asks <see cref="FollowGround"/> about that many columns round every edit. 0 for ground
        /// whose columns are independent.
        /// </summary>
        int Reach { get; }

        /// <summary>
        /// Says where the gaps of the listed columns are: for each column <c>c</c>, <c>spans.Count[c]</c> and, for
        /// its spans <c>s = c · LiquidField.MaxSpans + k</c> from the lowest up, <c>Floor[s]</c>, <c>Ceil[s]</c>
        /// (<see cref="LiquidMath.Sky"/> when open to the sky) and <c>Kind[s]</c>. At most
        /// <see cref="LiquidField.MaxSpans"/> spans: with more gaps than that, keep the highest (the open sky) in the
        /// last one.
        /// <para>
        /// Called for every column when the field is made (<paramref name="initial"/>: the ground may then also put
        /// the liquid it holds into <c>Depth</c>, <c>Type</c> and <c>Mud</c> — they are zero), and afterwards for
        /// the columns marked dirty (their liquid has been set aside: leave <c>Depth</c>, <c>Type</c>, <c>Mud</c>
        /// alone, the field puts it back into the new spans).
        /// </para>
        /// </summary>
        void BuildSpans(NativeArray<int> columns, LiquidSpans spans, bool initial);

        /// <summary>
        /// The listed columns keep their spans, but their floors and ceilings may have moved: put them where the
        /// ground is now. Where a floor with liquid on it moved, record by how much in <c>spans.Activity[c]</c> (keep
        /// the larger) and set the column's tile in <c>spans.Wake</c> — the liquid there wakes and is drawn again.
        /// Returns whether anything was looked at. Ground that says all it knows in <see cref="BuildSpans"/> returns false.
        /// </summary>
        bool FollowGround(NativeArray<int> columns, LiquidSpans spans);

        /// <summary>
        /// The liquid of the listed columns has changed (after a tick: every column being simulated; after an edit:
        /// the rebuilt ones). A host that keeps its own copy of the liquid — cells that are saved, say — takes it
        /// here. Nothing to do for most.
        /// </summary>
        void LiquidChanged(NativeArray<int> columns, LiquidSpans spans);
    }

    /// <summary>The spans of a <see cref="LiquidField"/>, as its ground reads and writes them (span <c>s</c> of column <c>c</c>: <c>c · MaxSpans + k</c>).</summary>
    public struct LiquidSpans
    {
        /// <summary>Spans per column (0 … <see cref="LiquidField.MaxSpans"/>).</summary>
        public NativeArray<byte> Count;
        /// <summary>
        /// What a span's floor is made of, for rain soaking in: 0 sealed (rock, concrete: takes nothing), 1 dense soil,
        /// 2 loose soil, 3 turf. The rates are in <see cref="LiquidTuning"/>.
        /// </summary>
        public NativeArray<byte> Kind;
        /// <summary>Liquid type per span (1-based; 0 = none).</summary>
        public NativeArray<byte> Type;
        /// <summary>Floor and ceiling of each span (m); liquid depth (m); share of rainwater in it (0..1).</summary>
        public NativeArray<float> Floor, Ceil, Depth, Mud;
        /// <summary>Per column: the largest change of the liquid's surface this tick (m). See <see cref="ILiquidGround.FollowGround"/>.</summary>
        public NativeArray<float> Activity;
        /// <summary>Per activity tile (<see cref="TileSize"/> columns a side, <see cref="TilesX"/> a row): 1 = wake it.</summary>
        public NativeArray<byte> Wake;
        public int SizeX, SizeZ, TilesX, TileSize;
        /// <summary>Side of a column (m).</summary>
        public float Cell;
        public byte Water, Rain;
    }
}
