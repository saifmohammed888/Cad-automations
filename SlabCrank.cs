// SlabCrank.cs - AutoCAD 2027 slab panel detection and reference-style crank symbols.
// Single-file plugin: pure geometry core (namespace SlabCrank.Core, no AutoCAD types)
// plus AutoCAD commands (namespace SlabCrank). Target: net10.0-windows, x64.
//
// Commands: CRANKSCOPE, CRANKINSPECT, CRANKGENERATE, CRANKVOID, CRANKUNITS, CRANKCLEAR,
//           CRANKSELFTEST, CRANKVERSION
//
// Conventions (all values in settings.json):
//   L            = clear (face-to-face) span through the panel's bar line.
//   Span rule    = L < MinSpanIn (8 in): skipped (per direction). Otherwise two cranked bars from
//                  opposite supports; cranks need a support at both ends.
//   Crank        = bar starts at the support's outer face, runs straight, jogs 3.27 in over 2.31 in,
//                  the jog's END at L/4 from that support's inner face, then continues to the far
//                  support's outer face. After the jogs the two bars are 6 in apart.
//   Through      = a neighbour no deeper than 50 in, lying across the panel's whole width, has no
//                  bars of its own in that direction: the cranks run on to its far support.
//   Extra bar    = at a discontinuous end (nothing beyond the support) a straight bar runs from the
//                  support's outer face to the L/4 bend.
//   Edge strip   = a shallow slab strip (< 36 in) between a support and the building edge: cranked
//                  bars continue through it to the edge; the strip gets no bars in that direction.
//   Narrow band  = in a strip panel <= 36 in wide, cranked bars continue through same-band
//                  neighbours to the building edge.
//   Safety       = every bar segment must stay inside its panel, its supports, or the strip it runs
//                  through; small enclosed cells get no bars until confirmed with CRANKVOID; drawing
//                  units must be known (INSUNITS) or confirmed once per drawing.
// The symbols are schematic plan representations only. They do not define bar size, spacing,
// bend height, radius, anchorage or structural adequacy.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.Colors;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.EditorInput;
using Autodesk.AutoCAD.Geometry;
using Autodesk.AutoCAD.Runtime;
using AcApp = Autodesk.AutoCAD.ApplicationServices.Application;
using AcException = Autodesk.AutoCAD.Runtime.Exception;
using SlabCrank.Core;

[assembly: CommandClass(typeof(SlabCrank.Commands))]

namespace SlabCrank.Core
{
    // ------------------------------------------------------------------ settings

    public sealed class CrankSettings
    {
        // Layer name patterns (* and ? wildcards, case-insensitive). First matching role wins.
        public string[] BeamLayers { get; set; } = { "*BEAM*", "*BM", "CNB*", "*CONCEAL*" };   // CNB = concealed beams
        public string[] ColumnLayers { get; set; } = { "COL*", "*-COL*", "*_COL*", "*COLUMN*" };
        public string[] WallLayers { get; set; } = { "*WALL*" };
        public string[] SlabEdgeLayers { get; set; } = { "*SLAB*EDGE*", "*EDGE*SLAB*", "*SLABEDGE*" };
        public string[] OpeningLayers { get; set; } = { "*OPENING*", "*VOID*", "*SHAFT*", "*CUTOUT*", "*CUT-OUT*" };
        // Block names treated as columns when the entity's layer has no role (e.g. column blocks inserted on layer 0).
        public string[] ColumnBlockNames { get; set; } = { "*COL*", "*COLUMN*" };
        public bool IgnoreHiddenLayers { get; set; } = true;     // skip entities on frozen / off layers

        // Beam representation: Auto (detect), Faces (two lines per beam) or Centerlines.
        // Centerline beams are converted to faces only when CenterlineBeamWidthIn > 0 (never guessed).
        public string BeamRepresentation { get; set; } = "Auto";
        public double CenterlineBeamWidthIn { get; set; } = 0;
        public bool KeepWallOnlyStructures { get; set; } = true; // wall groups with paired faces are supports

        // Drawing units per inch. null = use INSUNITS, or the units confirmed once per drawing.
        public double? UnitsPerInch { get; set; } = null;

        public double SnapToleranceIn { get; set; } = 0.05;
        public double MinSpanIn { get; set; } = 8.0;
        public double MinBeamWidthIn { get; set; } = 3.0;
        public double MaxBeamWidthIn { get; set; } = 18.0;

        public double JogOffsetIn { get; set; } = 3.27;
        public double BendRunIn { get; set; } = 2.31;
        public string BendAnchor { get; set; } = "Middle";     // Middle | Start | End: the part of the jog placed at L/4
        public string SpanConvention { get; set; } = "Clear";  // Clear | Centerline
        public int JogSense { get; set; } = 1;                 // +1 matches the reference

        public string[] OpeningLabelWords { get; set; } =
            { "LIFT", "STAIR", "OPENING", "CUT-OUT", "CUTOUT", "VOID", "SHAFT", "DUCT" };
        public double ReviewSmallPanelMaxSpanIn { get; set; } = 72.0;
        // When the drawing itself marks openings (cross, label, opening-layer outline), small unmarked cells are slab.
        public bool AutoConfirmSmallCellsWhenOpeningsMarked { get; set; } = true;

        public double CrankedBarSpacingIn { get; set; } = 6.0;     // distance between the cranked parts
        public bool AddExtraBarsAtDiscontinuousEnds { get; set; } = true;
        public double ExtraBarOffsetIn { get; set; } = 5.08;       // beyond the arriving cranked bar
        public double EdgeStripMaxDepthIn { get; set; } = 36.0;
        public bool NarrowPanelBetweenBeams { get; set; } = true;  // a strip wider than the strips along both its long sides is slab
        public double BandToleranceIn { get; set; } = 1.0;
        public double LateralShiftStepIn { get; set; } = 6.0;
        public double EndOverhangToleranceIn { get; set; } = 0.5;  // allowed overshoot at a bar's very end (e.g. sloped edges)

        // Detailing convention (agreed standard follows Sample 3; Sample 2 used BendAnchor = "Start",
        // ContinuityAtSupports = true, ExtraBarsAt = "EndsWithoutContinuity").
        public bool ContinuityAtSupports { get; set; } = false;    // bar starting at a support shared by two long spans begins at the neighbour's L/4
        public double ContinuityMinSpanIn { get; set; } = 108.0;   // both spans must be at least this long
        public string ExtraBarsAt { get; set; } = "DiscontinuousEnds"; // DiscontinuousEnds | EndsWithoutContinuity | ExteriorAndOpenings

        // Drafting style. The defaults keep the plain symbols; settings can switch on a sample's style.
        public string JogPattern { get; set; } = "Mirrored";       // Mirrored (Sample 3) | Parallel (Sample 2)
        public double ParallelExtraOffset1In { get; set; } = 4.77; // extra bar inward of bar A's start line
        public double ParallelExtraOffset2In { get; set; } = 0.13; // extra bar beside bar B's long run
        public string SecondBarLinetype { get; set; } = "";        // e.g. HIDDEN: bar B and the extras; empty = by layer
        public bool ExtraBarsSolid { get; set; } = false;          // extra bars stay continuous whatever the cranks use
        public double SecondBarLinetypeScale { get; set; } = 1.0;
        // Steps of L/4 to a drafted station, as [largest L/4, station] in inches, ascending. Empty = exact L/4.
        public double[][] BendStationTable { get; set; } = new double[0][];
        public double ScopeGrowMaxIn { get; set; } = 72.0;         // a scope grows to take in structure it cuts, up to this far on each side (0 = off)
        public double BendRoundToIn { get; set; } = 0;            // L/4 from the beam face, rounded to the nearest multiple of this (0 = off); wins over the table
        public bool MoveBarsToFit { get; set; } = false;           // when a pair does not fit its bar line, try other lines across the panel
        public bool BarsMayRunThroughColumns { get; set; } = false; // keep the bar line when a column lies on it beyond the support
        public double JogFlipWhenOtherSpanOverIn { get; set; } = 0; // mirrored jogs reverse in a direction whose perpendicular span exceeds this (0 = off)
        public double StraightBarsMaxSpanIn { get; set; } = 0;     // a direction with a span up to this gets straight bars (0 = off)
        public double StraightBarsBelowSpanIn { get; set; } = 0;   // a direction with a span under this gets straight bars (0 = off)
        public bool StraightBarsAcrossNeighbours { get; set; } = false; // straight bars of neighbouring panels in a row become one pair
        public bool OneLabelPerStraightRow { get; set; } = true;   // along a shared pair, only the longest panels keep their label
        public double StraightBarsStripMinIn { get; set; } = 0;    // a strip this shallow keeps its own straight bars and takes in no neighbour's (0 = off)
        public double BridgeBeamGapsUpToIn { get; set; } = 0;      // joins a gap up to this long between two free ends of one beam line (0 = report only)
        public bool KeepBarsWhenNoClearLine { get; set; } = false; // a beam or strip beyond the support at every offset no longer skips the direction
        public double CrankThroughNeighbourBelowIn { get; set; } = 0; // a crank runs on through a neighbour this shallow lying across its whole width, to the neighbour's far support (0 = off)
        public bool InteriorStripsStraight { get; set; } = false; // a narrow strip with slab beyond both ends gets straight bars at any length
        public bool StackedPanelsShareDetail { get; set; } = false; // panels stacked on the same support lines take one bend station and the same extra bars
        public double StackedSpanToleranceIn { get; set; } = 6.0;  // spans this close, on a shared support line, count as stacked
        public string ConcealedBeamPosition { get; set; } = "Center";   // Center | AlignToBeam: line up with a beam framing into the side | CenterOrColumn: on a column near the centre
        public bool ConcealedBeamDrawOnly { get; set; } = false;   // the beam is drawn, but bars run through as if it were not there
        public bool ConcealedBeamBarsRunStraight { get; set; } = false; // bars along a divided span run straight across the beam

        // Learn this drawing's conventions (never its bar positions) from a completed reference area, when it has one.
        public bool LearnFromReference { get; set; } = false;
        public string[] ReferenceLayers { get; set; } = { "REINF" };
        public string[] ReferenceLabelLayers { get; set; } = { "REINF", "DIM" };
        public double StraightShortSpanWhenLongOverShort { get; set; } = 0; // one-way panel: when long / short exceeds this, the short span gets straight bars (0 = off)
        public double StraightBarsMaxLongSideIn { get; set; } = 0; // small panels get straight bars: long side up to this (0 = off)
        public double StraightBarsMaxShortSideIn { get; set; } = 0;

        // Annotations are added with the bars only when switched on. Bar sizes and spacings come ONLY from
        // these rules: they are engineering values, never derived from geometry.
        public bool AddAnnotations { get; set; } = false;
        public string DimStyle { get; set; } = "";                 // used when the drawing has it; otherwise the current style
        public string StationDimText { get; set; } = "{\\H0.7x;<>}";
        public string StationDimText1 { get; set; } = "{\\H0.77778x;<>}"; // the first dimension of each pair
        public double LabelAlongX { get; set; } = 0.23;            // distribution label position along a horizontal span, from its start
        public double LabelAlongY { get; set; } = 0.75;            // the same for a vertical span
        public double StationDimOffset1In { get; set; } = 4.88;
        public double StationDimOffset2In { get; set; } = 6.15;
        public double DistributionDimOffsetIn { get; set; } = 18.0;
        public LabelRule[] SpanLabels { get; set; } = new LabelRule[0];     // distribution dimension text by span
        public LabelRule[] PanelLabels { get; set; } = new LabelRule[0];    // centre text for small panels, by long side
        public double PanelLabelMaxLongSideIn { get; set; } = 90.0;
        public string BothWaysWord { get; set; } = "Both ways";
        public string DistributionTextFormat { get; set; } = "{\\H0.66667x;<>}"; // <> is replaced by the label
        public string LabelTextStyle { get; set; } = "";
        public double LabelTextHeightIn { get; set; } = 6.0;
        public short LabelTextColor { get; set; } = 1;
        public short DimColor { get; set; } = 256;                 // 256 = by layer
        public double DimScale { get; set; } = 0;                  // overrides on each dimension; 0 = as the dimension style has it
        public double DimArrowIn { get; set; } = 0;
        public double StationDimTextIn { get; set; } = 0;
        public string DimTextStyle { get; set; } = "";
        public double DotRadiusIn { get; set; } = 0.6;
        public bool SkipSizeDimWhenNoRoom { get; set; } = false;
        public double PanelLabelMinLongSideIn { get; set; } = 0;  // a panel whose longer side is under this gets no labels (0 = label every panel)   // a strip too narrow for the offset carries no size dimension
        public double OpeningNameLargeMinSideIn { get; set; } = 0; // an unnamed opening whose shorter side reaches this takes the large name (0 = no names)
        public string OpeningNameLarge { get; set; } = "STAIRCASE";
        public string OpeningNameSmall { get; set; } = "LIFT";

        // Concealed beams: a clear span above this limit gets one at its centre, across the span (0 = off).
        public double ConcealedBeamSpanIn { get; set; } = 0;
        public double ConcealedBeamWidthIn { get; set; } = 8.0;
        public string ConcealedBeamLabel { get; set; } = "C.B";    // empty = no text
        public double ConcealedBeamColumnWithinIn { get; set; } = 24.0; // CenterOrColumn: how far a column may be from the span's centre
        public string ConcealedBeamLayer { get; set; } = "SLABCRANK-CB";
        public short ConcealedBeamColor { get; set; } = 5;
        public string ConcealedBeamHatch { get; set; } = "ANSI37";
        public double ConcealedBeamHatchScale { get; set; } = 50.0;
        public short ConcealedBeamHatchColor { get; set; } = 8;

        // Bar diameters by the panel's longer clear span (a rule of thumb from the user). When set, these replace
        // SpanLabels and PanelLabels. Spacings stay separate because the size rule does not give them.
        public BarSizeRule[] BarSizes { get; set; } = new BarSizeRule[0];
        public LabelRule[] SpanSpacings { get; set; } = new LabelRule[0];   // spacing in inches, by span
        public LabelRule[] PanelSpacings { get; set; } = new LabelRule[0];  // spacing in inches for "Both ways" panels, by longer span

        public string CrankLayer { get; set; } = "SLABCRANK-GENERATED";
        public short CrankColor { get; set; } = 3;
        public string InspectLayer { get; set; } = "SLABCRANK-INSPECT";
        public double InspectTextHeightIn { get; set; } = 4.0;
        public string ReportFolder { get; set; } = "";

        // The agreed standard: the architect's rules, drafted in the style of Samples 1 and 3.
        // Written to settings.json when no file exists yet, so a new machine starts from it.
        // Values marked "samples" were measured on the reinforcement samples of 2026-11-04 (7 used to derive, 3 held back to test).
        public static CrankSettings Standard() => new CrankSettings
        {
            BendAnchor = "End",
            // The drafter's majority practice, measured on the 10 samples of 2026-11-04.
            BendRoundToIn = 0,                     // the jog ends at L/4 from the beam face, unrounded
            JogPattern = "Mirrored",
            ExtraBarsAt = "DiscontinuousEnds",     // extra bars at exterior and edge ends; rarely at openings
            SecondBarLinetype = "HIDDEN",
            SecondBarLinetypeScale = 5,
            ExtraBarsSolid = true,
            StraightBarsBelowSpanIn = 100,         // spans under 100 in are straight
            StraightBarsMaxLongSideIn = 128,       // a panel up to 128 x 54 in is straight both ways
            StraightBarsMaxShortSideIn = 54,
            StraightShortSpanWhenLongOverShort = 2.2, // a panel over 2.2 times as long as it is wide spans one way: its short span is straight
            CrankThroughNeighbourBelowIn = 50,     // cranks run on through a shallow neighbour across their whole width
            OneLabelPerStraightRow = false,        // every panel keeps its own label
            BridgeBeamGapsUpToIn = 10,             // a beam face broken by a short gap is still one support
            KeepBarsWhenNoClearLine = true,        // bars stop at the support, so what lies beyond it cannot remove them
            StraightBarsAcrossNeighbours = true,
            StraightBarsStripMinIn = 30,
            InteriorStripsStraight = true,
            StackedPanelsShareDetail = true,
            AddAnnotations = true,
            DimStyle = "Rohith",
            StationDimText = "",
            StationDimText1 = "",
            BothWaysWord = "Bothways",
            DistributionTextFormat = "{\\H0.55556x;<>}",
            LabelTextStyle = "ARIALA",
            LabelTextHeightIn = 4.792,
            SkipSizeDimWhenNoRoom = true,
            OpeningNameLargeMinSideIn = 70,
            LabelTextColor = 20,
            DimColor = 20,
            DimScale = 1.5,
            DimArrowIn = 2,
            StationDimTextIn = 4,
            DimTextStyle = "ARIALA",
            StationDimOffset1In = 3.69,
            StationDimOffset2In = 4.07,
            ConcealedBeamLabel = "",
            ConcealedBeamColor = 8,
            ConcealedBeamHatchScale = 30,
            PanelLabelMaxLongSideIn = 107,         // samples: panels up to 106 in are labelled once as "Bothways"
            PanelLabelMinLongSideIn = 59,          // samples: panels under about 5 ft are left unlabelled for legibility
            ConcealedBeamSpanIn = 180,
            ConcealedBeamPosition = "CenterOrColumn",
            ConcealedBeamDrawOnly = true,
            MoveBarsToFit = true,
            BarsMayRunThroughColumns = true,
            BarSizes = new[]
            {
                // samples: bigger bars along the shorter span
                new BarSizeRule { MaxLongSpanIn = 130, LongDia = 8, ShortDia = 8 },
                new BarSizeRule { MaxLongSpanIn = 240, LongDia = 8, ShortDia = 10 },
                new BarSizeRule { MaxLongSpanIn = 100000, LongDia = 10, ShortDia = 10 },
            },
            // samples: 6 in, closing to 5 in along spans of 200 in and over
            SpanSpacings = new[] { new LabelRule { MinIn = 0, MaxIn = 199.99, Text = "6" }, new LabelRule { MinIn = 200, MaxIn = 100000, Text = "5" } },
            PanelSpacings = new[] { new LabelRule { MinIn = 0, MaxIn = 100000, Text = "6" } },
        };
    }

    public sealed class LabelRule
    {
        public double MinIn { get; set; }
        public double MaxIn { get; set; }
        public string Text { get; set; } = "";
    }

    public sealed class BarSizeRule
    {
        public double MaxLongSpanIn { get; set; }   // applies when the panel's longer clear span is at most this
        public int LongDia { get; set; }            // bar diameter in mm along the longer span
        public int ShortDia { get; set; }           // bar diameter in mm along the shorter span
    }

    // ------------------------------------------------------------------ primitives

    public readonly struct V2
    {
        public readonly double X, Y;
        public V2(double x, double y) { X = x; Y = y; }
        public static V2 operator +(V2 a, V2 b) => new V2(a.X + b.X, a.Y + b.Y);
        public static V2 operator -(V2 a, V2 b) => new V2(a.X - b.X, a.Y - b.Y);
        public static V2 operator *(V2 a, double k) => new V2(a.X * k, a.Y * k);
        public static V2 operator -(V2 a) => new V2(-a.X, -a.Y);
        public double Dot(V2 b) => X * b.X + Y * b.Y;
        public double Cross(V2 b) => X * b.Y - Y * b.X;
        public double Len => Math.Sqrt(X * X + Y * Y);
        public V2 Unit() { double l = Len; return l > 0 ? new V2(X / l, Y / l) : this; }
        public double Dist(V2 b) => (this - b).Len;
        public override string ToString() =>
            string.Format(CultureInfo.InvariantCulture, "({0:0.###},{1:0.###})", X, Y);
    }

    public enum Role { Beam, Column, Wall, SlabEdge, Opening }

    public sealed class InSeg
    {
        public V2 A, B; public Role Role; public string Src;
        public InSeg(V2 a, V2 b, Role r, string src) { A = a; B = b; Role = r; Src = src; }
    }

    public sealed class InText { public V2 P; public string S; }

    public sealed class InputModel
    {
        public List<InSeg> Segs = new List<InSeg>();
        public List<List<V2>> Columns = new List<List<V2>>();
        public List<InText> Texts = new List<InText>();
        public List<V2> VoidPoints = new List<V2>();
        public List<V2> SlabPoints = new List<V2>();
        public List<V2> OpeningPoints = new List<V2>();        // centroids of closed outlines on opening layers
        public List<(V2 A, V2 B)> LooseLines = new List<(V2, V2)>(); // lines on layers without a role: possible opening crosses (e.g. layer 0)
        // Anywhere in model space, whatever the scope: a completed reference area to learn conventions from.
        public List<List<V2>> RefCurves = new List<List<V2>>();
        public List<(V2 At, string Text)> RefTexts = new List<(V2, string)>();
        public List<(V2 A, V2 B, double RotDeg, string Text)> RefDims = new List<(V2, V2, double, string)>();
        public Dictionary<string, int> LayerCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        public double UnitsPerInch = 1.0;
        public V2? ScopeMin, ScopeMax;                         // used to warn when the scope cuts the structure
        public List<List<V2>> AvoidBands = new List<List<V2>>(); // drawn-only concealed beams: bars along them keep clear
        public List<string> ExtractNotes = new List<string>();
    }

    // Unclassified must stay first: it is the default value of a new Face.
    public enum FaceClass { Unclassified, Outer, Sliver, Column, Strip, Slab, Opening, Unresolved }

    public sealed class Face
    {
        public List<V2> Poly;
        public double Area, Thick, ShortSide, LongSide, Fill;
        public V2 Centroid, Ex, Ey;
        public FaceClass Cls;
        public string Reason = "";
        public string StripKind = "BEAM";
        public int Component;
        public List<List<V2>> Holes = new List<List<V2>>();
        public bool Contains(V2 q) => G.Inside(q, Poly) && !Holes.Any(h => G.Inside(q, h));
    }

    public enum SpanType { Skip, Crank }

    public sealed class Bar
    {
        public string Kind;          // CRANK | STRAIGHT | EXTRA
        public List<V2> Pts;
        public string Linetype = "";

        // As drafted: a crank with a line type has it from its start up to the end of the jog, then runs by layer.
        public List<(List<V2> Pts, string Linetype)> Parts()
        {
            if (Kind == "CRANK" && Pts.Count == 4 && !string.IsNullOrEmpty(Linetype))
                return new List<(List<V2>, string)> { (new List<V2> { Pts[0], Pts[1], Pts[2] }, Linetype), (new List<V2> { Pts[2], Pts[3] }, "") };
            return new List<(List<V2>, string)> { (Pts, Linetype) };
        }
    }

    // A dimension, text or dot drawn with the bars.
    public sealed class Annot
    {
        public string Kind;          // DIM | TEXT | DOT | CB | CBTEXT
        public V2 A, B, Line;        // DIM: measured points and dimension line point. TEXT, DOT, CBTEXT: position in A
        public List<V2> Poly;        // CB: outline
        public bool HasTextAt;       // DIM: place the text at TextAt instead of the middle
        public V2 TextAt;
        public double Rotation;      // radians
        public string Text = "";
        public string Tag = "";
    }

    public sealed class SpanResult
    {
        public string Dir;
        public Panel Owner;
        public SpanType Type = SpanType.Skip;
        public double L, Quarter, W1, W2, Shift;
        public V2 C, P1, P2, D, V, O1, O2, End1, End2;
        public string Support1 = "", Support2 = "", Beyond1 = "", Beyond2 = "";
        public Face Edge1, Edge2, Band1, Band2, Nb1, Nb2;
        public bool Clear = true;
        public string Reason = "";
        public List<Bar> Bars = new List<Bar>();
        public double BendStartA, BendEndA, BendStartB, BendEndB;
        public double StationCap;                              // a stacked panel's smaller bend station, when one applies
        public bool ForceExtra1, ForceExtra2;                  // extra bars taken from a stacked panel
        public List<Panel> RunPanels = new List<Panel>();      // panels a shared straight pair runs on through, in order
        public bool Eligible => Bars.Count > 0;
    }

    public sealed class Panel
    {
        public bool NoPanelLabel;    // a larger neighbour in its row carries the label
        public string Id;
        public Face Face;
        public V2 RefPoint;
        public bool NeedsReview, Confirmed;
        public List<SpanResult> Spans = new List<SpanResult>();
        public List<string> Notes = new List<string>();
    }

    public sealed class Model
    {
        public List<Panel> Panels = new List<Panel>();
        public List<Face> Faces = new List<Face>();
        public List<(V2 A, V2 B, Role R)> Edges = new List<(V2, V2, Role)>();
        public List<(V2 A, V2 B)> RejectedSegs = new List<(V2, V2)>();
        public List<V2> Markers = new List<V2>();
        public List<List<V2>> AvoidBands = new List<List<V2>>();
        public List<V2> DanglingEnds = new List<V2>();
        public List<string> Diag = new List<string>();
        public List<Annot> Annots = new List<Annot>();
        public List<(V2 A, V2 B, string Tag)> CenterLines = new List<(V2, V2, string)>(); // each slab's two centre lines, face to face
        public string Fatal;                                    // set when the drawing cannot be interpreted
        public int EligibleSpans => Panels.Sum(p => p.Spans.Count(s => s.Eligible));
    }

    // ------------------------------------------------------------------ geometry helpers

    public static class G
    {
        public static double Area(IList<V2> p)
        {
            double a = 0;
            for (int i = 0; i < p.Count; i++) a += p[i].Cross(p[(i + 1) % p.Count]);
            return 0.5 * a;
        }

        public static double Perimeter(IList<V2> p)
        {
            double s = 0;
            for (int i = 0; i < p.Count; i++) s += p[i].Dist(p[(i + 1) % p.Count]);
            return s;
        }

        public static V2 Centroid(IList<V2> p)
        {
            double a = Area(p), cx = 0, cy = 0;
            if (Math.Abs(a) < 1e-12) return p.Aggregate(new V2(0, 0), (s, q) => s + q) * (1.0 / p.Count);
            for (int i = 0; i < p.Count; i++)
            {
                V2 u = p[i], w = p[(i + 1) % p.Count];
                double k = u.Cross(w);
                cx += (u.X + w.X) * k; cy += (u.Y + w.Y) * k;
            }
            return new V2(cx / (6 * a), cy / (6 * a));
        }

        public static bool Inside(V2 q, IList<V2> p)
        {
            bool c = false;
            for (int i = 0, j = p.Count - 1; i < p.Count; j = i++)
            {
                if ((p[i].Y > q.Y) != (p[j].Y > q.Y) &&
                    q.X < (p[j].X - p[i].X) * (q.Y - p[i].Y) / (p[j].Y - p[i].Y) + p[i].X) c = !c;
            }
            return c;
        }

        // Distance from q to segment ab, and the clamped parameter.
        public static double SegDist(V2 q, V2 a, V2 b, out double t)
        {
            V2 d = b - a; double l2 = d.Dot(d);
            t = l2 <= 0 ? 0 : Math.Max(0, Math.Min(1, (q - a).Dot(d) / l2));
            return q.Dist(a + d * t);
        }

        // Line-line parameters: point = a + (b-a)t = c + (d-c)u.
        public static bool Intersect(V2 a, V2 b, V2 c, V2 d, out double t, out double u)
        {
            V2 r = b - a, s = d - c; double den = r.Cross(s);
            t = u = 0;
            if (Math.Abs(den) < 1e-12) return false;
            t = (c - a).Cross(s) / den; u = (c - a).Cross(r) / den;
            return true;
        }

        public static List<V2> Simplify(List<V2> poly, double tol)
        {
            var r = new List<V2>(poly);
            bool changed = true;
            while (changed && r.Count > 3)
            {
                changed = false;
                for (int i = 0; i < r.Count; i++)
                {
                    V2 a = r[(i - 1 + r.Count) % r.Count], b = r[i], c = r[(i + 1) % r.Count];
                    if (a.Dist(b) <= tol * 0.5 ||
                        (Math.Abs((b - a).Cross(c - b)) <= tol * Math.Max(a.Dist(b), b.Dist(c)) && (b - a).Dot(c - b) > 0))
                    { r.RemoveAt(i); changed = true; break; }
                }
            }
            return r;
        }

        // Dominant orthogonal axes of a polygon (edge directions folded into [0,90) degrees).
        public static void Axes(IList<V2> p, out V2 ex, out V2 ey) =>
            AxesOfEdges(p.Select((q, i) => (q, p[(i + 1) % p.Count])), out ex, out ey);

        public static void AxesOfEdges(IEnumerable<(V2 a, V2 b)> edges, out V2 ex, out V2 ey)
        {
            var hist = new Dictionary<double, double>();
            var angs = new List<(double ang, double len)>();
            foreach (var (ea, eb) in edges)
            {
                V2 d = eb - ea;
                if (d.Len <= 0) continue;
                double ang = Math.Atan2(d.Y, d.X) * 180 / Math.PI;
                ang = ((ang % 90) + 90) % 90;
                angs.Add((ang, d.Len));
                double bin = Math.Round(ang * 2) / 2 % 90;
                hist.TryGetValue(bin, out double w); hist[bin] = w + d.Len;
            }
            if (hist.Count == 0) { ex = new V2(1, 0); ey = new V2(0, 1); return; }
            double top = hist.OrderByDescending(kv => kv.Value).First().Key;
            double sw = 0, sa = 0;
            foreach (var (ang, len) in angs)
            {
                double diff = ang - top;
                if (diff > 45) diff -= 90;
                if (diff < -45) diff += 90;
                if (Math.Abs(diff) <= 0.75) { sw += len; sa += diff * len; }
            }
            double best = (top + (sw > 0 ? sa / sw : 0)) * Math.PI / 180;
            ex = new V2(Math.Cos(best), Math.Sin(best));
            ey = new V2(-Math.Sin(best), Math.Cos(best));
        }

        public static void Extent(IList<V2> p, V2 ax, out double lo, out double hi)
        {
            lo = double.MaxValue; hi = double.MinValue;
            foreach (var q in p) { double v = q.Dot(ax); lo = Math.Min(lo, v); hi = Math.Max(hi, v); }
        }

        public static bool SegTouchesRect(V2 a, V2 b, V2 mn, V2 mx)
        {
            bool In(V2 q) => q.X >= mn.X && q.X <= mx.X && q.Y >= mn.Y && q.Y <= mx.Y;
            if (In(a) || In(b)) return true;
            var c = new[] { mn, new V2(mx.X, mn.Y), mx, new V2(mn.X, mx.Y) };
            for (int i = 0; i < 4; i++)
                if (Intersect(a, b, c[i], c[(i + 1) % 4], out double t, out double u) && t >= 0 && t <= 1 && u >= 0 && u <= 1)
                    return true;
            return false;
        }
    }

    // ------------------------------------------------------------------ pipeline

    public static class Pipeline
    {
        // A scope that cuts the structure loses every panel it touches. The box grows to the ends of the structure read
        // so far, never past the limit from where it was picked. True when it grew: read again with the new box.
        public static bool GrowScope(InputModel im, V2 pickedMn, V2 pickedMx, CrankSettings s, double u, ref V2 mn, ref V2 mx)
        {
            if (s.ScopeGrowMaxIn <= 0) return false;
            double reach = s.ScopeGrowMaxIn * u, pad = u;
            var pts = im.Segs.SelectMany(x => new[] { x.A, x.B }).Concat(im.Columns.SelectMany(c => c)).ToList();
            if (pts.Count == 0) return false;
            V2 a = new V2(Math.Max(pickedMn.X - reach, Math.Min(mn.X, pts.Min(q => q.X) - pad)), Math.Max(pickedMn.Y - reach, Math.Min(mn.Y, pts.Min(q => q.Y) - pad)));
            V2 b = new V2(Math.Min(pickedMx.X + reach, Math.Max(mx.X, pts.Max(q => q.X) + pad)), Math.Min(pickedMx.Y + reach, Math.Max(mx.Y, pts.Max(q => q.Y) + pad)));
            bool grew = a.Dist(mn) > 1e-6 * u || b.Dist(mx) > 1e-6 * u;
            mn = a; mx = b;
            return grew;
        }

        // Spans above the limit get a concealed beam at their centre, then the plan is re-read with it in place, since
        // the beam changes every panel it divides. A span still over the limit is divided again on the next pass.
        public static Model Run(InputModel input, CrankSettings s)
        {
            if (s.ConcealedBeamSpanIn <= 0) return RunOnce(input, s);
            var work = new InputModel
            {
                Segs = new List<InSeg>(input.Segs), Columns = input.Columns, Texts = input.Texts, VoidPoints = input.VoidPoints, SlabPoints = input.SlabPoints,
                OpeningPoints = input.OpeningPoints, LooseLines = input.LooseLines, LayerCounts = input.LayerCounts, UnitsPerInch = input.UnitsPerInch,
                ScopeMin = input.ScopeMin, ScopeMax = input.ScopeMax, ExtractNotes = input.ExtractNotes, AvoidBands = input.AvoidBands,
            };
            var beams = new List<List<V2>>();
            Model m = null;
            for (int pass = 0; pass < 5; pass++)
            {
                m = RunOnce(work, s);
                if (m.Fatal != null) return m;
                var found = FindConcealedBeams(m, s, input.UnitsPerInch);
                if (found.Count == 0) break;
                if (s.ConcealedBeamDrawOnly)
                {
                    // Read once more so bars running along a beam are placed clear of it.
                    beams.AddRange(found);
                    work.AvoidBands = found;
                    m = RunOnce(work, s);
                    if (m.Fatal != null) return m;
                    break;
                }
                foreach (var rect in found)
                {
                    work.Segs.Add(new InSeg(rect[0], rect[1], Role.Beam, "concealed beam"));
                    work.Segs.Add(new InSeg(rect[2], rect[3], Role.Beam, "concealed beam"));
                    beams.Add(rect);
                }
            }
            foreach (var rect in beams)
            {
                m.Annots.Add(new Annot { Kind = "CB", Poly = rect, Tag = "concealed-beam" });
                if (!string.IsNullOrEmpty(s.ConcealedBeamLabel)) m.Annots.Add(new Annot { Kind = "CBTEXT", A = (rect[0] + rect[2]) * 0.5, Text = s.ConcealedBeamLabel, Tag = "concealed-beam-label" });
                MoveLabelsOffBeam(m, rect, input.UnitsPerInch);
            }
            if (beams.Count > 0) m.Diag.Add($"Concealed beams added: {beams.Count} (clear span over {s.ConcealedBeamSpanIn} in, {s.ConcealedBeamPosition}{(s.ConcealedBeamDrawOnly ? ", drawn only" : "")}).");
            if (!s.ConcealedBeamDrawOnly && s.ConcealedBeamBarsRunStraight) RunStraightAcrossBeams(m, beams, s, input.UnitsPerInch);
            return m;
        }

        // A distribution dimension lying on a concealed beam is hard to read: it moves clear, with the dots on its line.
        static void MoveLabelsOffBeam(Model m, List<V2> rect, double u)
        {
            V2 along = (rect[1] - rect[0]).Unit(), across = (rect[3] - rect[0]).Unit();
            double width = (rect[3] - rect[0]).Len, clear = 11 * u;   // room for the text beside its line
            foreach (var dim in m.Annots.Where(x => x.Kind == "DIM" && x.Tag.EndsWith("-distribution")).ToList())
            {
                if (Math.Abs((dim.B - dim.A).Unit().Dot(along)) < 0.9) continue;
                double t = (dim.A - rect[0]).Dot(across);
                if (t < -clear || t > width + clear) continue;
                string id = dim.Tag.Substring(0, dim.Tag.IndexOf('-'));
                var panel = m.Panels.FirstOrDefault(p => p.Id == id);
                V2 shift = across * (t < width / 2 ? -(t + clear) : width + clear - t);
                if (panel == null || !panel.Face.Contains((dim.A + dim.B) * 0.5 + shift)) continue;
                foreach (var dot in m.Annots.Where(x => x.Kind == "DOT" && x.Tag.StartsWith(id + "-") && Math.Abs((x.A - dim.A).Dot(across)) < 1e-6 * u))
                    dot.A = dot.A + shift;
                dim.A = dim.A + shift; dim.B = dim.B + shift; dim.Line = dim.Line + shift; dim.TextAt = dim.TextAt + shift;
            }
        }

        // The panels either side of a dividing beam share one straight pair along the divided span.
        static void RunStraightAcrossBeams(Model m, List<List<V2>> beams, CrankSettings s, double u)
        {
            double step = s.ConcealedBeamWidthIn * u / 2 + 2 * s.SnapToleranceIn * u, h = s.CrankedBarSpacingIn * u / 2;
            foreach (var rect in beams)
            {
                V2 mid = (rect[0] + rect[2]) * 0.5, across = (rect[3] - rect[0]).Unit();
                var low = m.Panels.FirstOrDefault(p => p.Face.Cls == FaceClass.Slab && p.Face.Contains(mid - across * step));
                var high = m.Panels.FirstOrDefault(p => p.Face.Cls == FaceClass.Slab && p.Face.Contains(mid + across * step));
                if (low == null || high == null) continue;
                string dir = Math.Abs(across.Dot(low.Face.Ex)) > 0.9 ? "X" : "Y";
                var a = low.Spans.First(x => x.Dir == dir); var b = high.Spans.First(x => x.Dir == dir);
                V2 d = a.D, lat = new V2(-d.Y, d.X), c = (a.C + b.C) * 0.5;
                if ((b.P2 - a.P1).Dot(d) < 0) { var t = a; a = b; b = t; }
                V2 from = a.Beyond1 == "EDGE" ? a.End1 : a.O1, to = b.Beyond2 == "EDGE" ? b.End2 : b.O2;
                V2 On(V2 q, double off) => c + d * (q - c).Dot(d) + lat * off;
                a.Bars.Clear(); b.Bars.Clear();
                a.Bars.Add(new Bar { Kind = "STRAIGHT", Pts = new List<V2> { On(from, h), On(to, h) } });
                a.Bars.Add(new Bar { Kind = "STRAIGHT", Pts = new List<V2> { On(from, -h), On(to, -h) } });
                a.Reason = "straight across the concealed beam"; b.Type = SpanType.Skip; b.Reason = "covered by the straight bars across the concealed beam";
                m.Annots.RemoveAll(x => x.Tag.StartsWith(low.Id + "-" + dir + "-station") || x.Tag.StartsWith(high.Id + "-" + dir + "-station") || x.Tag.StartsWith(high.Id + "-" + dir + "-distribution"));
            }
        }

        static List<List<V2>> FindConcealedBeams(Model m, CrankSettings s, double u)
        {
            var found = new List<List<V2>>();
            double half = s.ConcealedBeamWidthIn * u / 2, snap = s.SnapToleranceIn * u;
            bool Ok(string x) => x == "BEAM" || x == "WALL" || x == "COLUMN";
            foreach (var p in m.Panels.Where(x => x.Face.Cls == FaceClass.Slab))
            {
                // A beam that divides the panel changes its spans, so only the longest is settled per pass. A drawn-only beam changes nothing.
                var over = p.Spans.Where(x => x.L > s.ConcealedBeamSpanIn * u + snap && Ok(x.Support1) && Ok(x.Support2)).OrderByDescending(x => x.L).ToList();
                foreach (var sp in s.ConcealedBeamDrawOnly ? over : over.Take(1).ToList())
                {
                    V2 mid = sp.P1 + sp.D * (sp.L / 2);
                    if (!Chord(p.Face.Poly, mid, sp.V, out double t1, out int e1, out double t2, out int e2)) continue;
                    V2 end1 = mid + sp.V * t1, end2 = mid + sp.V * t2;
                    Support(m, p.Face, end1, -sp.V, e1, s, u, out double w1);
                    Support(m, p.Face, end2, sp.V, e2, s, u, out double w2);
                    V2 a = end1 - sp.V * w1, b = end2 + sp.V * w2;
                    double lo = 0, hi = 0;
                    if (string.Equals(s.ConcealedBeamPosition, "AlignToBeam", StringComparison.OrdinalIgnoreCase) && AlignedBeamBand(m, p.Face, sp, end1, end2, w1, w2, s, u, out lo, out hi))
                    {
                        found.Add(new List<V2> { a + sp.D * (lo - a.Dot(sp.D)), b + sp.D * (lo - b.Dot(sp.D)), b + sp.D * (hi - b.Dot(sp.D)), a + sp.D * (hi - a.Dot(sp.D)) });
                        continue;
                    }
                    double at = mid.Dot(sp.D);
                    if (string.Equals(s.ConcealedBeamPosition, "CenterOrColumn", StringComparison.OrdinalIgnoreCase)) at = ColumnNearCentre(m, sp, end1.Dot(sp.V) - w1, end2.Dot(sp.V) + w2, s, u, at);
                    found.Add(new List<V2> { a + sp.D * (at - half - a.Dot(sp.D)), b + sp.D * (at - half - b.Dot(sp.D)), b + sp.D * (at + half - b.Dot(sp.D)), a + sp.D * (at + half - a.Dot(sp.D)) });
                }
            }
            return found;
        }

        // The centre of the column on either long side of the panel nearest the span's centre, within the set distance.
        static double ColumnNearCentre(Model m, SpanResult sp, double side1, double side2, CrankSettings s, double u, double centre)
        {
            double best = centre, bestD = (s.ConcealedBeamColumnWithinIn + s.SnapToleranceIn) * u, reach = s.MaxBeamWidthIn * u;
            foreach (var c in m.Faces.Where(x => x.Cls == FaceClass.Column))
            {
                G.Extent(c.Poly, sp.V, out double v0, out double v1);
                if (v1 < side1 - reach || v0 > side2 + reach) continue;
                G.Extent(c.Poly, sp.D, out double d0, out double d1);
                double at = (d0 + d1) / 2, dist = Math.Abs(at - centre);
                if (dist <= bestD) { best = at; bestD = dist; }
            }
            return best;
        }

        // A concealed beam continues a beam that frames into the side of the panel: pairs of parallel lines outside
        // either side, a beam width apart, inside the span. Picks the pair nearest the span centre.
        static bool AlignedBeamBand(Model m, Face f, SpanResult sp, V2 end1, V2 end2, double w1, double w2, CrankSettings s, double u, out double lo, out double hi)
        {
            lo = hi = 0;
            double snap = s.SnapToleranceIn * u, near = sp.P1.Dot(sp.D) + 12 * u, far = sp.P2.Dot(sp.D) - 12 * u, centre = (sp.P1.Dot(sp.D) + sp.P2.Dot(sp.D)) / 2;
            double side1 = end1.Dot(sp.V) - w1, side2 = end2.Dot(sp.V) + w2;
            var lines = new List<double>();
            foreach (var e in m.Edges)
            {
                V2 ev = e.B - e.A;
                if (e.R == Role.Column || ev.Len <= snap || Math.Abs(ev.Unit().Dot(sp.D)) > 0.035) continue;
                double at = e.A.Dot(sp.D);
                if (at <= near || at >= far) continue;
                double v0 = Math.Min(e.A.Dot(sp.V), e.B.Dot(sp.V)), v1 = Math.Max(e.A.Dot(sp.V), e.B.Dot(sp.V));
                bool outside = Math.Abs(v1 - side1) <= snap || Math.Abs(v0 - side2) <= snap;
                if (outside) lines.Add(at);
            }
            lines.Sort();
            double best = double.MaxValue; bool ok = false;
            // A beam along an opening's edge is preferred within the middle half of the span: it needs carrying across.
            var openingEdges = new List<double>();
            foreach (var o in m.Faces.Where(x => x.Cls == FaceClass.Opening))
            {
                G.Extent(o.Poly, sp.V, out double v0, out double v1);
                if (v1 < side1 - 200 * u || v0 > side2 + 200 * u) continue;   // the opening is on this panel's row or column
                G.Extent(o.Poly, sp.D, out double d0, out double d1);
                openingEdges.Add(d0); openingEdges.Add(d1);
            }
            for (int i = 0; i + 1 < lines.Count; i++)
            {
                double w = lines[i + 1] - lines[i];
                if (w < s.MinBeamWidthIn * u || w > s.MaxBeamWidthIn * u) continue;
                double mid = (lines[i] + lines[i + 1]) / 2, d = Math.Abs(mid - centre);
                bool opening = d <= sp.L / 4 && openingEdges.Any(e => Math.Abs(e - lines[i]) <= snap || Math.Abs(e - lines[i + 1]) <= snap);
                double rank = opening ? d - sp.L : d;
                if (rank < best) { best = rank; lo = lines[i]; hi = lines[i + 1]; ok = true; }
            }
            return ok;
        }

        public static bool IsStraightSpan(Face f, double L, CrankSettings s, double u)
        {
            double tol = s.SnapToleranceIn * u;
            bool panel = s.StraightBarsMaxLongSideIn > 0 && f.LongSide <= s.StraightBarsMaxLongSideIn * u + tol && f.ShortSide <= s.StraightBarsMaxShortSideIn * u + tol;
            bool oneWay = s.StraightShortSpanWhenLongOverShort > 0 && L <= f.ShortSide + tol && f.LongSide > s.StraightShortSpanWhenLongOverShort * f.ShortSide;
            return panel || oneWay || (s.StraightBarsMaxSpanIn > 0 && L <= s.StraightBarsMaxSpanIn * u + tol) || (s.StraightBarsBelowSpanIn > 0 && L < s.StraightBarsBelowSpanIn * u - tol);
        }

        static Model RunOnce(InputModel input, CrankSettings s)
        {
            var m = new Model { AvoidBands = input.AvoidBands };
            double u = input.UnitsPerInch;
            double snap = s.SnapToleranceIn * u;
            m.Diag.AddRange(input.ExtractNotes);

            // 0. Input segments (columns contribute their footprint edges).
            var segs = new List<InSeg>();
            foreach (var sg in input.Segs) if (sg.A.Dist(sg.B) > snap) segs.Add(sg);
            for (int ci = 0; ci < input.Columns.Count; ci++)
            {
                var c = input.Columns[ci];
                for (int i = 0; i < c.Count; i++)
                {
                    V2 a = c[i], b = c[(i + 1) % c.Count];
                    if (a.Dist(b) > snap) segs.Add(new InSeg(a, b, Role.Column, "column#" + (ci + 1)));
                }
            }
            m.Diag.Add($"Input: {input.Segs.Count} segments, {input.Columns.Count} column footprints, {input.Texts.Count} texts.");
            if (!segs.Any(x => x.Role == Role.Beam || x.Role == Role.Column || x.Role == Role.Wall))
            {
                m.Fatal = "No beam, column or wall geometry matched the layer patterns inside the scope. Layers in model space: " +
                          string.Join(", ", input.LayerCounts.OrderByDescending(kv => kv.Value).Take(25).Select(kv => $"{kv.Key} ({kv.Value})")) +
                          ". Set BeamLayers / ColumnLayers / WallLayers in settings.json.";
                return m;
            }

            // 0b. Beam representation: faces (two lines per beam) or centerlines.
            segs = ResolveBeamRepresentation(segs, s, u, m);
            if (m.Fatal != null) return m;

            // 1. Opening markers: crosses (two non-structural lines crossing near their middles) and
            //    closed outlines on opening layers. Opening-layer lines never become supports.
            G.AxesOfEdges(segs.Where(x => x.Role == Role.Beam || x.Role == Role.Wall).Select(x => (x.A, x.B)), out V2 axX, out V2 axY);
            segs = ExtractMarkers(segs, axX, s, u, m);
            m.Markers.AddRange(input.OpeningPoints);
            segs = segs.Where(x => x.Role != Role.Opening).ToList();

            // 2. Structural connectivity: drop frames, titles and annotation.
            segs = FilterConnected(segs, snap, s, u, m);
            BridgeBeamGaps(segs, s, u, m);

            // 3-5. Snap, node, build planar graph, prune dangling edges.
            var g = new Graph(snap);
            g.Build(segs);
            g.PruneDangling(m);
            if (input.ScopeMin.HasValue && input.ScopeMax.HasValue)
            {
                V2 smn = input.ScopeMin.Value, smx = input.ScopeMax.Value; double near = 1.0 * u;
                var cut = m.DanglingEnds.Where(q => Math.Abs(q.X - smn.X) <= near || Math.Abs(q.X - smx.X) <= near ||
                                                    Math.Abs(q.Y - smn.Y) <= near || Math.Abs(q.Y - smx.Y) <= near).ToList();
                if (cut.Count > 0)
                    m.Diag.Add($"SCOPE: {cut.Count} open line end(s) lie on the scope boundary (e.g. {cut[0]}): the scope cuts the structure. Enlarge CRANKSCOPE to include the whole plan.");
            }
            foreach (var e in g.Edges) m.Edges.Add((g.Nodes[e.Key.Item1], g.Nodes[e.Key.Item2], e.Value));

            // 6. Faces.
            foreach (var (loop, comp) in g.TraceFaces()) { var f = MakeFace(loop, snap); f.Component = comp; m.Faces.Add(f); }
            AttachHoles(m);

            // 7. Classification.
            Classify(m, input, s, u, g);

            // 8. Panels, spans, cranks.
            BuildPanels(m, input, s, u);
            return m;
        }

        // Drafters leave a short gap in a beam face where a concealed beam frames in. Left open, the gap joins the panel to the
        // beam strip and its supports are lost. Only two free ends of the same line, facing each other, are joined.
        static void BridgeBeamGaps(List<InSeg> segs, CrankSettings s, double u, Model m)
        {
            if (s.BridgeBeamGapsUpToIn <= 0) return;
            double snap = s.SnapToleranceIn * u, reach = s.BridgeBeamGapsUpToIn * u, line = s.SnapToleranceIn * u;
            var beams = segs.Where(x => x.Role == Role.Beam).ToList();
            bool Free(V2 p, InSeg self) => !segs.Any(o => !ReferenceEquals(o, self) && G.SegDist(p, o.A, o.B, out _) <= snap);
            var ends = new List<(V2 P, V2 Out, InSeg Seg)>();
            foreach (var b in beams)
            {
                V2 d = (b.B - b.A).Unit();
                if (Free(b.A, b)) ends.Add((b.A, -d, b));
                if (Free(b.B, b)) ends.Add((b.B, d, b));
            }
            var added = new List<InSeg>();
            var used = new HashSet<int>();
            for (int i = 0; i < ends.Count; i++)
            {
                if (used.Contains(i)) continue;
                int best = -1; double bestGap = reach + snap;
                for (int j = i + 1; j < ends.Count; j++)
                {
                    if (used.Contains(j) || ReferenceEquals(ends[i].Seg, ends[j].Seg)) continue;
                    V2 gap = ends[j].P - ends[i].P;
                    double along = gap.Dot(ends[i].Out);
                    if (along <= snap || along >= bestGap) continue;
                    if (ends[i].Out.Dot(ends[j].Out) > -0.999 || Math.Abs(gap.Cross(ends[i].Out)) > line) continue;
                    best = j; bestGap = along;
                }
                if (best < 0) continue;
                used.Add(i); used.Add(best);
                added.Add(new InSeg(ends[i].P, ends[best].P, Role.Beam, "gap"));
            }
            segs.AddRange(added);
            if (added.Count > 0) m.Diag.Add($"Joined {added.Count} short gap(s) in beam lines, up to {s.BridgeBeamGapsUpToIn} in, e.g. at {added[0].A}.");
        }

        static List<InSeg> FilterConnected(List<InSeg> segs, double snap, CrankSettings s, double u, Model m)
        {
            int n = segs.Count;
            var parent = Enumerable.Range(0, n).ToArray();
            int Find(int i) { while (parent[i] != i) { parent[i] = parent[parent[i]]; i = parent[i]; } return i; }
            var box = segs.Select(sg => (Math.Min(sg.A.X, sg.B.X) - snap, Math.Min(sg.A.Y, sg.B.Y) - snap,
                                         Math.Max(sg.A.X, sg.B.X) + snap, Math.Max(sg.A.Y, sg.B.Y) + snap)).ToArray();
            for (int i = 0; i < n; i++)
                for (int j = i + 1; j < n; j++)
                {
                    if (box[i].Item3 < box[j].Item1 || box[j].Item3 < box[i].Item1 ||
                        box[i].Item4 < box[j].Item2 || box[j].Item4 < box[i].Item2) continue;
                    if (Touch(segs[i], segs[j], snap)) parent[Find(i)] = Find(j);
                }
            var groups = Enumerable.Range(0, n).GroupBy(Find).ToList();
            var keep = new List<InSeg>();
            var allWalls = segs.Where(x => x.Role == Role.Wall).ToList();
            (double x0, double y0, double x1, double y1) Box(List<int> ids) =>
                (ids.Min(i => Math.Min(segs[i].A.X, segs[i].B.X)), ids.Min(i => Math.Min(segs[i].A.Y, segs[i].B.Y)),
                 ids.Max(i => Math.Max(segs[i].A.X, segs[i].B.X)), ids.Max(i => Math.Max(segs[i].A.Y, segs[i].B.Y)));
            var structBoxes = groups.Select(gr => gr.ToList()).Where(ids => ids.Any(i => segs[i].Role == Role.Beam || segs[i].Role == Role.Column))
                                    .Select(Box).ToList();
            foreach (var grp in groups)
            {
                var ids = grp.ToList();
                bool structural = ids.Any(i => segs[i].Role == Role.Beam || segs[i].Role == Role.Column);
                if (!structural && s.KeepWallOnlyStructures && ids.Any(i => segs[i].Role == Role.Wall))
                {
                    // Wall faces may sit in different groups when nothing joins them: pair against all walls.
                    double paired = PairedFraction(ids.Select(i => segs[i]).Where(x => x.Role == Role.Wall).ToList(), allWalls, s, u);
                    var bx = Box(ids);
                    bool enclosesStructure = structBoxes.Any(b => bx.x0 < b.x0 && bx.y0 < b.y0 && bx.x1 > b.x1 && bx.y1 > b.y1);
                    if (paired >= 0.5 && !enclosesStructure)
                    { structural = true; m.Diag.Add($"Wall-only group of {ids.Count} segments kept as supports ({paired:P0} of its length has a parallel face)."); }
                    else if (paired >= 0.5)
                        m.Diag.Add($"Wall-only group of {ids.Count} segments encloses the beam/column structure: treated as a drafting frame.");
                }
                if (structural)
                    keep.AddRange(ids.Select(i => segs[i]));
                else
                {
                    foreach (var i in ids) m.RejectedSegs.Add((segs[i].A, segs[i].B));
                    var roles = string.Join(",", ids.Select(i => segs[i].Role.ToString()).Distinct());
                    var src = string.Join(",", ids.Select(i => segs[i].Src).Distinct().Take(6));
                    m.Diag.Add($"REJECTED {ids.Count} {roles} segment(s) not connected to beams/columns (frame, title or annotation). Sources: {src}");
                }
            }
            return keep;
        }

        // Fraction of segment length that has a parallel partner MinBeam..MaxBeam away (beam/wall faces).
        static double PairedFraction(List<InSeg> list, CrankSettings s, double u) => PairedFraction(list, list, s, u);

        static double PairedFraction(List<InSeg> list, List<InSeg> pool, CrankSettings s, double u)
        {
            double total = 0, paired = 0, lo = s.MinBeamWidthIn * u, hi = s.MaxBeamWidthIn * u;
            foreach (var a in list)
            {
                V2 t = (a.B - a.A).Unit(); double len = a.A.Dist(a.B); total += len;
                V2 n = new V2(-t.Y, t.X);
                foreach (var b in pool)
                {
                    if (ReferenceEquals(a, b)) continue;
                    V2 tb = (b.B - b.A).Unit();
                    if (Math.Abs(t.Cross(tb)) > 0.035) continue;
                    double off = Math.Abs((b.A - a.A).Dot(n));
                    if (off < lo || off > hi) continue;
                    double s0 = Math.Min((b.A - a.A).Dot(t), (b.B - a.A).Dot(t)), s1 = Math.Max((b.A - a.A).Dot(t), (b.B - a.A).Dot(t));
                    if (Math.Min(s1, len) - Math.Max(s0, 0) > 0.25 * len) { paired += len; break; }
                }
            }
            return total > 0 ? paired / total : 0;
        }

        static List<InSeg> ResolveBeamRepresentation(List<InSeg> segs, CrankSettings s, double u, Model m)
        {
            var beams = segs.Where(x => x.Role == Role.Beam).ToList();
            if (beams.Count == 0) return segs;
            string mode = s.BeamRepresentation ?? "Auto";
            double paired = PairedFraction(beams, s, u);
            if (mode.Equals("Auto", StringComparison.OrdinalIgnoreCase))
            {
                mode = paired >= 0.4 ? "Faces" : paired <= 0.15 ? "Centerlines" : "Faces";
                m.Diag.Add($"Beam representation detected: {mode} ({paired:P0} of beam length has a parallel face {s.MinBeamWidthIn}-{s.MaxBeamWidthIn} in away).");
                if (paired > 0.15 && paired < 0.4)
                    m.Diag.Add("WARNING: beam layer is a mix of paired and single lines; treated as faces. Check GAP and UNRESOLVED entries.");
            }
            if (!mode.Equals("Centerlines", StringComparison.OrdinalIgnoreCase)) return segs;
            if (s.CenterlineBeamWidthIn <= 0)
            {
                m.Fatal = "Beams appear to be drawn as single centerlines. Set \"CenterlineBeamWidthIn\" in settings.json to the beam width " +
                          "(or BeamRepresentation = \"Faces\" if they are faces). Widths are never guessed.";
                return segs;
            }
            var faces = CenterlinesToFaces(beams, s.CenterlineBeamWidthIn * u, s.SnapToleranceIn * u);
            m.Diag.Add($"Converted {beams.Count} beam centerline(s) to {faces.Count} face lines at {s.CenterlineBeamWidthIn} in width (user setting).");
            return segs.Where(x => x.Role != Role.Beam).Concat(faces).ToList();
        }

        // Offset each centerline by +-w/2, extended by w/2 at both ends so corners close; free ends get a cap.
        // Overshoots inside crossing beams are pruned later as dangling edges.
        public static List<InSeg> CenterlinesToFaces(List<InSeg> lines, double w, double snap)
        {
            var outp = new List<InSeg>();
            bool Free(V2 p, InSeg self) => !lines.Any(o => !ReferenceEquals(o, self) && G.SegDist(p, o.A, o.B, out _) <= snap);
            foreach (var c in lines)
            {
                V2 t = (c.B - c.A).Unit(), n = new V2(-t.Y, t.X);
                bool fa = Free(c.A, c), fb = Free(c.B, c);
                V2 a = c.A - t * (fa ? 0 : w / 2), b = c.B + t * (fb ? 0 : w / 2);
                outp.Add(new InSeg(a + n * (w / 2), b + n * (w / 2), Role.Beam, c.Src));
                outp.Add(new InSeg(a - n * (w / 2), b - n * (w / 2), Role.Beam, c.Src));
                if (fa) outp.Add(new InSeg(a + n * (w / 2), a - n * (w / 2), Role.Beam, c.Src));
                if (fb) outp.Add(new InSeg(b + n * (w / 2), b - n * (w / 2), Role.Beam, c.Src));
            }
            return outp;
        }

        static bool Touch(InSeg p, InSeg q, double snap)
        {
            if (G.SegDist(p.A, q.A, q.B, out _) <= snap || G.SegDist(p.B, q.A, q.B, out _) <= snap) return true;
            if (G.SegDist(q.A, p.A, p.B, out _) <= snap || G.SegDist(q.B, p.A, p.B, out _) <= snap) return true;
            return G.Intersect(p.A, p.B, q.A, q.B, out double t, out double w) && t >= 0 && t <= 1 && w >= 0 && w <= 1;
        }

        // Opening markers: two lines crossing near their middles. Non-structural lines qualify as before;
        // lines on beam/wall layers qualify only when both are oblique to the structure's axes (diagonal
        // crosses drawn on the beam layer). Beam faces run along the axes, so they never qualify.
        // An oblique line with a parallel face is a diagonal beam or wall: it stays a support.
        static List<InSeg> ExtractMarkers(List<InSeg> segs, V2 axX, CrankSettings s, double u, Model m)
        {
            var faces = segs.Where(x => x.Role == Role.Beam || x.Role == Role.Wall).ToList();
            bool HasFace(InSeg x) => (x.Role == Role.Beam || x.Role == Role.Wall) && PairedFraction(new List<InSeg> { x }, faces, s, u) > 0;
            bool Oblique(InSeg x)
            {
                V2 d = (x.B - x.A).Unit();
                double ang = Math.Atan2(d.Cross(axX) * -1, d.Dot(axX)) * 180 / Math.PI;
                ang = ((ang % 90) + 90) % 90;
                return ang > 15 && ang < 75;
            }
            bool Structural(InSeg x) => x.Role == Role.Beam || x.Role == Role.Wall;
            var drop = new HashSet<int>();
            for (int i = 0; i < segs.Count; i++)
            {
                if (segs[i].Role == Role.Column || (segs[i].Role == Role.Beam && !Oblique(segs[i]))) continue;
                for (int j = i + 1; j < segs.Count; j++)
                {
                    if (segs[j].Role == Role.Column || (segs[j].Role == Role.Beam && !Oblique(segs[j]))) continue;
                    if ((segs[i].Role == Role.Beam || segs[j].Role == Role.Beam) && !(Oblique(segs[i]) && Oblique(segs[j]))) continue;
                    if (Structural(segs[i]) && Structural(segs[j]) && !(Oblique(segs[i]) && Oblique(segs[j]))) continue;
                    if (G.Intersect(segs[i].A, segs[i].B, segs[j].A, segs[j].B, out double t, out double w) &&
                        t > 0.2 && t < 0.8 && w > 0.2 && w < 0.8)
                    {
                        if (HasFace(segs[i]) || HasFace(segs[j]))
                        {
                            m.Diag.Add($"UNRESOLVED: crossing oblique lines near {segs[i].A + (segs[i].B - segs[i].A) * t} have parallel faces; kept as supports, not an opening marker.");
                            continue;
                        }
                        m.Markers.Add(segs[i].A + (segs[i].B - segs[i].A) * t);
                        drop.Add(i); drop.Add(j);
                    }
                }
            }
            m.Diag.Add($"Opening cross markers found: {m.Markers.Count}.");
            return segs.Where((sg, i) => !drop.Contains(i)).ToList();
        }

        static Face MakeFace(List<V2> loop, double snap)
        {
            var f = new Face { Area = G.Area(loop), Cls = FaceClass.Unclassified };
            if (f.Area <= 0) { f.Poly = loop; f.Cls = FaceClass.Outer; return f; }
            f.Poly = G.Simplify(loop, snap);
            f.Centroid = G.Centroid(f.Poly);
            G.Axes(f.Poly, out f.Ex, out f.Ey);
            Metrics(f);
            return f;
        }

        // Area, fill and mean thickness, net of islands (holes).
        static void Metrics(Face f)
        {
            f.Area = G.Area(f.Poly) - f.Holes.Sum(h => Math.Abs(G.Area(h)));
            G.Extent(f.Poly, f.Ex, out double a0, out double a1);
            G.Extent(f.Poly, f.Ey, out double b0, out double b1);
            f.ShortSide = Math.Min(a1 - a0, b1 - b0);
            f.LongSide = Math.Max(a1 - a0, b1 - b0);
            f.Fill = f.Area / Math.Max(1e-9, (a1 - a0) * (b1 - b0));
            f.Thick = 2 * f.Area / (G.Perimeter(f.Poly) + f.Holes.Sum(h => G.Perimeter(h)));
        }

        // A disconnected component (e.g. a panel drawn as a separate rectangle inside a beam ring)
        // is an island: its outer loop becomes a hole of the smallest face of another component containing it.
        static void AttachHoles(Model m)
        {
            var bounded = m.Faces.Where(f => f.Cls != FaceClass.Outer).ToList();
            foreach (var o in m.Faces.Where(f => f.Cls == FaceClass.Outer))
            {
                var host = bounded.Where(f => f.Component != o.Component && G.Inside(o.Poly[0], f.Poly))
                                  .OrderBy(f => G.Area(f.Poly)).FirstOrDefault();
                if (host == null) continue;
                host.Holes.Add(o.Poly);
                Metrics(host);
            }
            int n = bounded.Count(f => f.Holes.Count > 0);
            if (n > 0) m.Diag.Add($"Islands: {n} face(s) contain disconnected geometry; islands subtracted before classification.");
        }

        static void Classify(Model m, InputModel input, CrankSettings s, double u, Graph g)
        {
            double maxBeam = s.MaxBeamWidthIn * u;
            var colAreas = input.Columns.Select(c => Math.Abs(G.Area(c))).ToList();
            foreach (var f in m.Faces)
            {
                if (f.Cls != FaceClass.Unclassified) continue;
                if (f.Thick < 0.5 * u) { f.Cls = FaceClass.Sliver; f.Reason = "thinner than 0.5 in"; continue; }

                int col = input.Columns.FindIndex(c => G.Inside(f.Centroid, c) && f.Contains(f.Centroid));
                double colFrac = g.RoleFraction(f.Poly, Role.Column);
                if ((col >= 0 && f.Area <= 1.05 * colAreas[col]) || (colFrac >= 0.6 && f.LongSide <= 4 * maxBeam))
                { f.Cls = FaceClass.Column; f.Reason = "column footprint"; continue; }

                bool straightStrip = f.Fill >= 0.8 && f.ShortSide <= maxBeam && f.LongSide >= 2 * f.ShortSide;
                bool networkStrip = f.Fill < 0.8 && f.Thick <= maxBeam;
                bool junction = f.LongSide <= maxBeam;
                if (straightStrip || networkStrip || junction)
                {
                    f.Cls = FaceClass.Strip;
                    f.Reason = straightStrip ? "beam/wall strip" : networkStrip ? "connected beam strips" : "junction cell";
                    f.StripKind = g.RoleFraction(f.Poly, Role.Wall) > g.RoleFraction(f.Poly, Role.Beam) ? "WALL" : "BEAM";
                    continue;
                }
                if (f.Fill < 0.6)
                {
                    f.Cls = FaceClass.Unresolved;
                    f.Reason = $"irregular region (fill {f.Fill:0.00})";
                    m.Diag.Add($"UNRESOLVED region near {f.Centroid}, {f.LongSide / u:0.#} x {f.ShortSide / u:0.#} in, fill {f.Fill:0.00}: " +
                               "probably a missing or broken beam face line merged a panel with beam strips. Not cranked; check GAP entries.");
                    continue;
                }
                f.Cls = FaceClass.Slab;
            }
            if (s.NarrowPanelBetweenBeams) PromoteStripsBetweenBeams(m, s, u);
            MarkersFromLooseLines(m, input);

            // Openings: cross markers, opening labels, user decisions.
            foreach (var f in m.Faces.Where(x => x.Cls == FaceClass.Slab))
            {
                if (m.Markers.Any(p => f.Contains(p))) { f.Cls = FaceClass.Opening; f.Reason = "crossed opening marker"; }
                var label = input.Texts.FirstOrDefault(t => f.Contains(t.P) &&
                    s.OpeningLabelWords.Any(w => t.S.ToUpperInvariant().Contains(w.ToUpperInvariant())));
                if (label != null) { f.Cls = FaceClass.Opening; f.Reason = "opening label '" + label.S.Replace("\\P", " ") + "'"; }
                if (input.VoidPoints.Any(p => f.Contains(p))) { f.Cls = FaceClass.Opening; f.Reason = "marked void by user (CRANKVOID)"; }
            }
            foreach (var f in m.Faces.Where(x => x.Cls == FaceClass.Opening))
                if (input.SlabPoints.Any(p => f.Contains(p)) && !input.VoidPoints.Any(p => f.Contains(p)))
                { f.Cls = FaceClass.Slab; f.Reason = "confirmed slab by user (CRANKVOID)"; }

            foreach (FaceClass c in Enum.GetValues(typeof(FaceClass)))
                m.Diag.Add($"Faces {c}: {m.Faces.Count(f => f.Cls == c)}");
        }

        // Lines on layers without a role mark an opening only as a cross that spans the panel: both oblique to its
        // axes, crossing near their middles, each at least half the panel's diagonal. Small marks and notes do not count.
        static void MarkersFromLooseLines(Model m, InputModel input)
        {
            bool Oblique(V2 a, V2 b, Face f)
            {
                double c = Math.Abs((b - a).Unit().Dot(f.Ex));
                return c > Math.Cos(75 * Math.PI / 180) && c < Math.Cos(15 * Math.PI / 180);
            }
            int found = 0;
            var ln = input.LooseLines;
            for (int i = 0; i < ln.Count; i++)
                for (int j = i + 1; j < ln.Count; j++)
                {
                    if (!G.Intersect(ln[i].A, ln[i].B, ln[j].A, ln[j].B, out double t, out double w) || t <= 0.2 || t >= 0.8 || w <= 0.2 || w >= 0.8) continue;
                    V2 p = ln[i].A + (ln[i].B - ln[i].A) * t;
                    var f = m.Faces.FirstOrDefault(x => x.Cls == FaceClass.Slab && x.Contains(p));
                    if (f == null) continue;
                    G.Extent(f.Poly, f.Ex, out double a0, out double a1);
                    G.Extent(f.Poly, f.Ey, out double b0, out double b1);
                    double diag = Math.Sqrt((a1 - a0) * (a1 - a0) + (b1 - b0) * (b1 - b0));
                    if (ln[i].A.Dist(ln[i].B) < 0.5 * diag || ln[j].A.Dist(ln[j].B) < 0.5 * diag) continue;
                    if (!Oblique(ln[i].A, ln[i].B, f) || !Oblique(ln[j].A, ln[j].B, f)) continue;
                    m.Markers.Add(p);
                    found++;
                }
            if (found > 0) m.Diag.Add($"Opening cross markers on layers without a role: {found}.");
        }

        // A beam has slab on at least one side. A straight strip with strips or columns along both long sides is
        // therefore the slab between two beams when it is wider than both; equal widths stay strips and are reported.
        static void PromoteStripsBetweenBeams(Model m, CrankSettings s, double u)
        {
            double snap = s.SnapToleranceIn * u;
            var promote = new List<Face>();
            foreach (var f in m.Faces.Where(x => x.Cls == FaceClass.Strip && x.Fill >= 0.8 && x.LongSide >= 2 * x.ShortSide && x.ShortSide >= s.MinSpanIn * u - snap))
            {
                bool longX = LongOf(f, f.Ex) >= LongOf(f, f.Ey);
                V2 along = longX ? f.Ex : f.Ey, across = longX ? f.Ey : f.Ex;
                G.Extent(f.Poly, along, out double lo, out double hi);
                G.Extent(f.Poly, across, out double c0, out double c1);
                double widest = 0; bool enclosed = true;
                foreach (double side in new[] { c0 - 2 * snap, c1 + 2 * snap })
                {
                    int thin = 0; var widths = new List<double>();
                    foreach (double t in new[] { 0.1, 0.3, 0.5, 0.7, 0.9 })
                    {
                        var g = FaceAt(m, along * (lo + (hi - lo) * t) + across * side, f);
                        if (g == null || (g.Cls != FaceClass.Strip && g.Cls != FaceClass.Column)) continue;
                        thin++;
                        if (g.Cls == FaceClass.Strip) widths.Add(LongOf(g, across));
                    }
                    if (thin < 3) { enclosed = false; break; }
                    if (widths.Count > 0) { widths.Sort(); widest = Math.Max(widest, widths[widths.Count / 2]); }
                }
                if (!enclosed) continue;
                if (f.ShortSide > widest + snap) promote.Add(f);
                else m.Diag.Add($"UNRESOLVED: strip near {f.Centroid}, {f.ShortSide / u:0.##} in wide, lies between strips at least as wide; kept as a beam strip. Confirm the drawing if it is slab.");
            }
            foreach (var f in promote)
            {
                f.Cls = FaceClass.Slab;
                f.Reason = "narrow panel: wider than the strips along both long sides";
            }
        }

        static double LongOf(Face f, V2 axis)
        {
            G.Extent(f.Poly, axis, out double lo, out double hi);
            return hi - lo;
        }

        static void BuildPanels(Model m, InputModel input, CrankSettings s, double u)
        {
            // Number panels in rows along the structure's dominant axes (stable for rotated plans).
            var cand = m.Faces.Where(f => f.Cls == FaceClass.Slab || f.Cls == FaceClass.Opening).ToList();
            V2 gx = new V2(1, 0), gy = new V2(0, 1);
            if (cand.Count > 0)
                G.AxesOfEdges(cand.SelectMany(f => f.Poly.Select((q, i) => (q, f.Poly[(i + 1) % f.Poly.Count]))), out gx, out gy);
            var faces = cand.OrderByDescending(f => Math.Round(f.Centroid.Dot(gy) / (12 * u)))
                            .ThenBy(f => f.Centroid.Dot(gx)).ToList();
            int k = 0;
            var spans = new List<SpanResult>();
            // A CRANKVOID decision is the user's, not evidence that the drawing marks its openings.
            bool autoConfirm = s.AutoConfirmSmallCellsWhenOpeningsMarked &&
                               cand.Any(f => f.Cls == FaceClass.Opening && !f.Reason.StartsWith("marked void"));
            foreach (var f in faces)
            {
                var p = new Panel { Id = "P" + (++k).ToString("00"), Face = f };
                m.Panels.Add(p);
                if (f.Cls == FaceClass.Opening) { p.Notes.Add("Excluded: " + f.Reason); continue; }
                if (!string.IsNullOrEmpty(f.Reason)) p.Notes.Add(f.Reason);
                if (f.Fill < 0.85) p.Notes.Add($"Nonrectangular (fill {f.Fill:0.00}); spans measured on a chord through the bar line.");
                if (f.Holes.Count > 0) p.Notes.Add($"Contains {f.Holes.Count} island(s) of unconnected geometry - spans ignore them; check.");

                p.RefPoint = f.Contains(f.Centroid) ? f.Centroid : InteriorPoint(f);
                foreach (var dir in new[] { "X", "Y" })
                {
                    V2 d = dir == "X" ? f.Ex : f.Ey, v = dir == "X" ? f.Ey : f.Ex;
                    if (Chord(f.Poly, p.RefPoint, d, out double ct1, out _, out double ct2, out _))
                        m.CenterLines.Add((p.RefPoint + d * ct1, p.RefPoint + d * ct2, p.Id + "-" + dir));
                    var sp = PlaceSpan(m, f, p.RefPoint, d, v, dir, s, u);
                    sp.Owner = p;
                    p.Spans.Add(sp); spans.Add(sp);
                }
                double maxSpan = p.Spans.Where(x => x.L > 0).Select(x => x.L).DefaultIfEmpty(0).Max();
                p.NeedsReview = maxSpan > 0 && maxSpan <= s.ReviewSmallPanelMaxSpanIn * u;
                p.Confirmed = input.SlabPoints.Any(q => f.Contains(q));
                if (p.NeedsReview && !p.Confirmed && autoConfirm)
                    p.Notes.Add("AUTO-CONFIRMED: small unmarked cell treated as slab because this drawing marks its openings. If it is a lift or stair, run CRANKVOID -> Void.");
                else if (p.NeedsReview && !p.Confirmed)
                {
                    // Possible lift/stair/shaft: no bars until the user decides (CRANKVOID -> Slab or Void).
                    p.Notes.Add("REVIEW: unconfirmed small enclosed cell (possible lift/stair/shaft). No bars until confirmed with CRANKVOID -> Slab or Void.");
                    foreach (var sp in p.Spans)
                        if (sp.Type != SpanType.Skip) { sp.Type = SpanType.Skip; sp.Reason = "unconfirmed small cell: run CRANKVOID and choose Slab or Void"; }
                }
                else if (p.NeedsReview) p.Notes.Add("Small enclosed cell confirmed as slab by the user (CRANKVOID).");
            }
            var consumed = Continuations(m, spans, s, u);
            foreach (var sp in spans.Where(x => !consumed.ContainsKey(x)))
                if (sp.Type != SpanType.Skip) MakeBarsOrRollBack(m, sp, s, u);

            // Coverage is decided only now that the covering bars exist; an uncovered neighbour generates on its own.
            foreach (var kv in consumed)
            {
                SpanResult gs = kv.Key, owner = kv.Value;
                Face nf = gs.Owner.Face;
                if (owner.Eligible && (owner.Edge1 == nf || owner.Edge2 == nf || owner.Band1 == nf || owner.Band2 == nf))
                { gs.Type = SpanType.Skip; gs.Reason = $"covered by {owner.Owner.Id} bars running through"; }
                else if (gs.Type != SpanType.Skip) MakeBars(m, gs, s, u);
            }
            if (s.StraightBarsAcrossNeighbours) MergeStraightRows(m, s, u);
            if (s.StackedPanelsShareDetail) ShareStackedDetail(m, s, u);
            if (s.AddAnnotations) Annotate(m, s, u);
        }

        // Panels stacked on a shared support line, with nearly the same span, keep their bends in line at the smallest
        // station. Panels on both the same lines also take each other's extra bars.
        static void ShareStackedDetail(Model m, CrankSettings s, double u)
        {
            double tol = (s.StackedSpanToleranceIn + s.SnapToleranceIn) * u, onLine = 0.5 * u;
            var spans = m.Panels.Where(p => p.Face.Cls == FaceClass.Slab).SelectMany(p => p.Spans).Where(x => x.Bars.Any(b => b.Kind == "CRANK")).ToList();
            bool HasExtra(SpanResult x, SpanResult frame, bool first) => x.Bars.Any(b => b.Kind == "EXTRA" &&
                ((b.Pts[0] + b.Pts[1]) * 0.5).Dot(frame.D) < (frame.P1.Dot(frame.D) + frame.P2.Dot(frame.D)) / 2 == first);
            var plan = new List<(SpanResult R, double Cap, bool E1, bool E2)>();
            foreach (var r in spans)
            {
                double own = Pipeline.BendStation(r.L / 4 / u, s) * u, cap = own, a0 = r.P1.Dot(r.D), a1 = r.P2.Dot(r.D);
                bool e1 = false, e2 = false;
                foreach (var o in spans.Where(x => x != r && x.Dir == r.Dir && Math.Abs(x.L - r.L) <= tol))
                {
                    double b0 = Math.Min(o.P1.Dot(r.D), o.P2.Dot(r.D)), b1 = Math.Max(o.P1.Dot(r.D), o.P2.Dot(r.D));
                    bool same0 = Math.Abs(a0 - b0) <= onLine, same1 = Math.Abs(a1 - b1) <= onLine;
                    if (!same0 && !same1) continue;
                    cap = Math.Min(cap, Pipeline.BendStation(o.L / 4 / u, s) * u);
                    if (same0 && same1) { e1 |= HasExtra(o, r, true) && !HasExtra(r, r, true); e2 |= HasExtra(o, r, false) && !HasExtra(r, r, false); }
                }
                if (cap < own - 1e-6 || e1 || e2) plan.Add((r, cap < own - 1e-6 ? cap : 0, e1, e2));
            }
            foreach (var (r, cap, e1, e2) in plan)
            {
                r.StationCap = cap; r.ForceExtra1 = e1; r.ForceExtra2 = e2;
                r.Bars.Clear(); r.Reason = "same detail as the stacked panel; ";
                MakeBars(m, r, s, u);
                if (r.Eligible) continue;
                r.StationCap = 0; r.ForceExtra1 = r.ForceExtra2 = false;
                r.Bars.Clear(); r.Reason = "";
                MakeBars(m, r, s, u);
            }
        }

        // Neighbouring panels of a row with straight bars in that direction share one pair, on the first panel's line.
        static void MergeStraightRows(Model m, CrankSettings s, double u)
        {
            double snap = s.SnapToleranceIn * u;
            bool Straight(SpanResult x) => x.Eligible && x.Bars.All(b => b.Kind == "STRAIGHT");
            foreach (var p in m.Panels.Where(x => x.Face.Cls == FaceClass.Slab).ToList())
                foreach (var sp in p.Spans.ToList())
                {
                    if (!Straight(sp) || sp.Reason.StartsWith("covered")) continue;
                    if (s.StraightBarsStripMinIn > 0 && sp.L < s.StraightBarsStripMinIn * u) continue;
                    G.Extent(p.Face.Poly, sp.V, out double own0, out double own1);
                    double lo = own0, hi = own1, hs = s.CrankedBarSpacingIn * u / 2;
                    while (true)
                    {
                        var g = FaceAt(m, sp.O2 + sp.D * (2 * snap), p.Face);
                        var np = g == null ? null : m.Panels.FirstOrDefault(x => x.Face == g && x.Face.Cls == FaceClass.Slab);
                        var ns = np?.Spans.FirstOrDefault(x => x.Dir == DirOf(sp.D, g));
                        if (ns == null) break;
                        // Another shared pair may already run through this panel; a strip the bars were extended into is finished with.
                        bool already = ns.Reason.Contains("straight bars running through");
                        if (sp.Edge2 != null || sp.Band2 != null || (!already && !Straight(ns))) break;
                        G.Extent(g.Poly, sp.V, out double l0, out double l1);
                        // A much wider neighbour, or a strip lying across the run, is detailed on its own.
                        if (!already && (l1 - l0 > 1.2 * (own1 - own0) || l1 - l0 > 2.5 * ns.L)) break;
                        // The pair must fit where the panels overlap, and moves there when it does not already.
                        double nlo = Math.Max(lo, l0), nhi = Math.Min(hi, l1);
                        if (nhi - nlo < 2 * hs + 2 * u) break;
                        double at = sp.C.Dot(sp.V), want = Math.Max(nlo + hs + u, Math.Min(nhi - hs - u, at));
                        if (Math.Abs(want - at) > 1e-6 * u)
                        {
                            V2 shift = sp.V * (want - at);
                            foreach (var b in sp.Bars) b.Pts = b.Pts.Select(q => q + shift).ToList();
                            sp.C = sp.C + shift;
                        }
                        foreach (var b in sp.Bars) b.Pts[1] = b.Pts[1] + sp.D * (ns.O2 - sp.O2).Dot(sp.D);
                        if (!already) { ns.Bars.Clear(); ns.Type = SpanType.Skip; ns.Reason = $"covered by {p.Id} straight bars running through"; }
                        sp.O2 = ns.O2; lo = nlo; hi = nhi;
                        sp.RunPanels.Add(np);
                    }
                    // Along a row, one label serves: a panel with a longer neighbour in the run gives up its own.
                    if (s.OneLabelPerStraightRow && sp.Dir == "X" && sp.RunPanels.Count > 0)
                    {
                        var row = new List<Panel> { p }; row.AddRange(sp.RunPanels);
                        double Span(Panel x) => x.Spans.First(y => y.Dir == "X").L;
                        for (int i = 0; i < row.Count; i++)
                            if ((i > 0 && Span(row[i - 1]) > Span(row[i])) || (i + 1 < row.Count && Span(row[i + 1]) > Span(row[i]))) row[i].NoPanelLabel = true;
                    }
                }
        }

        const double RuleToleranceIn = 0.05;

        static string LabelFor(LabelRule[] rules, double inches)
        {
            // The tolerance keeps a span measured as 143.9999 in from falling between two rules.
            foreach (var r in rules ?? new LabelRule[0])
                if (inches >= r.MinIn - RuleToleranceIn && inches <= r.MaxIn + RuleToleranceIn) return r.Text;
            return null;
        }

        // Dimensions, labels and dots for every span that has bars. Station dimensions follow from the bars. Label
        // text comes only from the settings rules; a span with no matching rule gets no label and is reported.
        static void Annotate(Model m, CrankSettings s, double u)
        {
            int unlabelled = 0;
            foreach (var p in m.Panels.Where(x => x.Face.Cls == FaceClass.Slab))
            {
                var eligible = p.Spans.Where(x => x.Eligible).ToList();
                double longSide = p.Face.LongSide / u;
                if (longSide < s.PanelLabelMinLongSideIn - RuleToleranceIn) continue;   // too small to label legibly
                bool useSizes = (s.BarSizes?.Length ?? 0) > 0;
                double longest = p.Spans.Select(x => x.L / u).DefaultIfEmpty(0).Max();
                var size = useSizes ? s.BarSizes.FirstOrDefault(x => longest <= x.MaxLongSpanIn + RuleToleranceIn) : null;
                // Small panels with equal diameters are labelled once as "Both ways"; otherwise each direction has its own.
                // A panel with only straight bars, such as a long interior strip, takes the smallest size and one label.
                // Shared pairs from its neighbours may be all the bars a panel has; it is still labelled.
                bool hasBars = eligible.Count > 0 || p.Spans.Any(x => x.Reason.Contains("straight bars running through"));
                bool allStraight = useSizes && hasBars && eligible.All(x => x.Bars.All(b => b.Kind == "STRAIGHT"));
                bool panelLabel = hasBars && (useSizes ? allStraight || (size != null && size.LongDia == size.ShortDia && longest < s.PanelLabelMaxLongSideIn - RuleToleranceIn) : longSide <= s.PanelLabelMaxLongSideIn);
                if (panelLabel && !p.NoPanelLabel)
                {
                    string spacing = useSizes ? LabelFor(s.PanelSpacings, longest) : null;
                    int bothDia = useSizes ? (allStraight ? s.BarSizes[0].LongDia : size.LongDia) : 0;
                    string text = useSizes ? (spacing == null ? null : "\\A1;" + s.BothWaysWord + "\\P" + bothDia + "%%C @ " + spacing + "\"c/c") : LabelFor(s.PanelLabels, longSide);
                    if (text != null)
                    {
                        foreach (var sp in eligible.Where(x => x.Bars.All(b => b.Kind == "STRAIGHT"))) MoveBarsOffLabel(m, p, sp, s, u);
                        m.Annots.Add(new Annot { Kind = "TEXT", A = ClearSpot(m, p, s, u), Text = text, Tag = p.Id + "-label" });
                    }
                    else unlabelled++;
                }
                var distLines = new Dictionary<string, double>();
                foreach (var sp in eligible)
                {
                    double rot = Math.Atan2(sp.D.Y, sp.D.X);
                    var cranks = sp.Bars.Where(b => b.Kind == "CRANK" && b.Pts.Count == 4).ToList();
                    if (cranks.Count >= 2)
                    {
                        var a = cranks[0].Pts; var b = cranks[1].Pts;
                        V2 n = (a[0] - a[3]) - sp.D * (a[0] - a[3]).Dot(sp.D);
                        n = n.Len > 1e-9 ? n.Unit() : new V2(-sp.D.Y, sp.D.X);
                        // Measured from the beam face to the part of the jog the bend station sets.
                        int at = s.BendAnchor.Equals("End", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
                        // Mirrored jogs: each dimension lies outside the pair, beside its own bar's long run.
                        bool mirrored = !string.Equals(s.JogPattern, "Parallel", StringComparison.OrdinalIgnoreCase);
                        V2 nA = mirrored ? -n : n, nB = mirrored ? n : n;
                        V2 faceA = a[at] - sp.D * (a[at] - sp.P1).Dot(sp.D);
                        m.Annots.Add(new Annot { Kind = "DIM", A = faceA, B = a[at], Line = a[at] + nA * (s.StationDimOffset1In * u), Rotation = rot, Text = s.StationDimText1, Tag = $"{p.Id}-{sp.Dir}-station1" });
                        V2 start2 = mirrored ? b[at] : b[at] + (a[3] - b[at]) - sp.D * (a[3] - b[at]).Dot(sp.D);   // bar B's station on its own long run, or on bar A's
                        V2 faceB = start2 + sp.D * (sp.P2 - start2).Dot(sp.D);
                        m.Annots.Add(new Annot { Kind = "DIM", A = start2, B = faceB, Line = faceB + nB * (s.StationDimOffset2In * u), Rotation = rot, Text = s.StationDimText, Tag = $"{p.Id}-{sp.Dir}-station2" });
                    }
                    if (panelLabel) continue;
                    string label;
                    if (useSizes)
                    {
                        string spacing = LabelFor(s.SpanSpacings, sp.L / u);
                        // This dimension runs along sp and crosses the bars of the other direction, so it names their size.
                        bool isLong = ReferenceEquals(sp, p.Spans.OrderByDescending(x => x.L).First());
                        label = size == null || spacing == null ? null : (isLong ? size.ShortDia : size.LongDia) + "%%C @ " + spacing + "\"c/c";
                    }
                    else label = LabelFor(s.SpanLabels, sp.L / u);
                    if (label == null) { unlabelled++; continue; }
                    V2 lat = new V2(-sp.D.Y, sp.D.X);
                    V2 lineAt = sp.C - lat * (s.DistributionDimOffsetIn * u);
                    if (!p.Face.Contains(lineAt)) lineAt = sp.C + lat * (s.DistributionDimOffsetIn * u);
                    bool narrow = !p.Face.Contains(lineAt);
                    if (narrow)
                    {
                        if (s.SkipSizeDimWhenNoRoom) continue;   // a strip with no room for the offset carries no size dimension
                        // A narrow panel has no room for the offset: the line runs near its edge, with the text clear of the bend dimensions.
                        G.Extent(p.Face.Poly, lat, out double side0, out double side1);
                        lineAt = sp.C + lat * (side1 - 3 * u - sp.C.Dot(lat));
                        if (!p.Face.Contains(lineAt)) lineAt = sp.C;
                    }
                    // The bars run on through an edge strip, so the size dimension covers it as well, to its far face.
                    V2 from = FarFaceOfEdge(m, sp.Edge1, sp.O1, -sp.D, s, u) ?? sp.P1, to = FarFaceOfEdge(m, sp.Edge2, sp.O2, sp.D, s, u) ?? sp.P2;
                    V2 A0 = lineAt + sp.D * (from - lineAt).Dot(sp.D), B0 = lineAt + sp.D * (to - lineAt).Dot(sp.D);
                    // Off the middle, as in the sample, so the labels of the two directions do not collide where they cross.
                    double along = narrow ? 0.5 : Math.Abs(sp.D.X) >= Math.Abs(sp.D.Y) ? s.LabelAlongX : s.LabelAlongY;
                    m.Annots.Add(new Annot { Kind = "DIM", A = A0, B = B0, Line = B0, Rotation = rot, Text = s.DistributionTextFormat.Replace("<>", label), Tag = $"{p.Id}-{sp.Dir}-distribution", HasTextAt = true, TextAt = A0 + (B0 - A0) * along });
                    distLines[sp.Dir] = lineAt.Dot(lat);
                }
                // A dot where a distribution line crosses each long run of the perpendicular bars.
                foreach (var sp in eligible)
                {
                    string other = sp.Dir == "X" ? "Y" : "X";
                    var os = p.Spans.FirstOrDefault(x => x.Dir == other);
                    if (os == null || !distLines.TryGetValue(other, out double at)) continue;
                    V2 lat = new V2(-os.D.Y, os.D.X);
                    foreach (var bar in sp.Bars.Where(b => b.Kind == "CRANK" && b.Pts.Count == 4))
                    {
                        V2 q = bar.Pts[3];
                        double t = (at - q.Dot(lat));
                        V2 dot = q + lat * t;
                        if (p.Face.Contains(dot)) m.Annots.Add(new Annot { Kind = "DOT", A = dot, Tag = $"{p.Id}-{sp.Dir}-dot" });
                    }
                }
            }
            if (unlabelled > 0) m.Diag.Add($"LABELS: {unlabelled} span(s) or panel(s) have no matching SpanLabels/PanelLabels rule, so no bar size or spacing text was added.");
            // An opening marked only by a cross is named from its size; one the drawing already names keeps that name.
            if (s.OpeningNameLargeMinSideIn > 0)
                foreach (var p in m.Panels.Where(x => x.Face.Cls == FaceClass.Opening && !x.Face.Reason.StartsWith("opening label")))
                {
                    string name = p.Face.ShortSide >= (s.OpeningNameLargeMinSideIn - RuleToleranceIn) * u ? s.OpeningNameLarge : s.OpeningNameSmall;
                    m.Annots.Add(new Annot { Kind = "TEXT", A = p.Face.Centroid, Text = "\\A1;" + name + "\\PCUT-OUT", Tag = p.Id + "-opening" });
                }
        }

        static V2? FarFaceOfEdge(Model m, Face edge, V2 outer, V2 d, CrankSettings s, double u)
        {
            if (edge == null) return null;
            V2 q = outer + d * (2 * s.SnapToleranceIn * u);
            return Chord(edge.Poly, q, d, out _, out _, out double t2, out _) ? q + d * t2 : (V2?)null;
        }

        // As the drafter does, a straight pair moves toward the side of its panel to leave the middle free for the label.
        static void MoveBarsOffLabel(Model m, Panel p, SpanResult sp, CrankSettings s, double u)
        {
            V2 lat = new V2(-sp.D.Y, sp.D.X);
            G.Extent(p.Face.Poly, lat, out double lo, out double hi);
            double hw = 21 * u * s.LabelTextHeightIn / 5.75, hh = 1.45 * s.LabelTextHeightIn * u, h = s.CrankedBarSpacingIn * u / 2;
            double need = (Math.Abs(sp.D.X) >= Math.Abs(sp.D.Y) ? hh : hw) + h + 2 * u, centre = p.RefPoint.Dot(lat), cur = sp.C.Dot(lat);
            foreach (int sign in new[] { -1, 1 })
            {
                double at = Math.Max(lo + h + 2 * u, Math.Min(hi - h - 2 * u, centre + sign * need));
                V2 shift = lat * (at - cur);
                bool ok = sp.Bars.All(b => Enumerable.Range(0, b.Pts.Count - 1).All(i =>
                    SegmentAllowed(m, sp, b.Pts[i] + shift, b.Pts[i + 1] + shift, s.SnapToleranceIn * u, s.EndOverhangToleranceIn * u, i == 0, i == b.Pts.Count - 2, out _)));
                if (!ok) continue;
                foreach (var b in sp.Bars) b.Pts = b.Pts.Select(q => q + shift).ToList();
                sp.C = sp.C + shift;
                return;
            }
        }

        // The place nearest the panel's reference point where a two-line label fits inside the panel without touching a bar.
        static V2 ClearSpot(Model m, Panel p, CrankSettings s, double u)
        {
            double hw = 21 * u * s.LabelTextHeightIn / 5.75, hh = 1.45 * s.LabelTextHeightIn * u, step = 2 * u;
            V2 ax = new V2(1, 0), ay = new V2(0, 1);
            G.Extent(p.Face.Poly, ax, out double x0, out double x1);
            G.Extent(p.Face.Poly, ay, out double y0, out double y1);
            var near = new List<V2>();
            foreach (var bar in m.Panels.SelectMany(x => x.Spans).SelectMany(x => x.Bars))
                for (int i = 0; i + 1 < bar.Pts.Count; i++)
                {
                    V2 a = bar.Pts[i], ab = bar.Pts[i + 1] - a;
                    int n = Math.Max(1, (int)(ab.Len / u));
                    for (int k = 0; k <= n; k++)
                    {
                        V2 q = a + ab * ((double)k / n);
                        if (q.X >= x0 && q.X <= x1 && q.Y >= y0 && q.Y <= y1) near.Add(q);
                    }
                }
            V2 best = p.RefPoint; double bestD = double.MaxValue;
            for (double x = x0 + hw; x <= x1 - hw; x += step)
                for (double y = y0 + hh; y <= y1 - hh; y += step)
                {
                    V2 c = new V2(x, y);
                    double d = c.Dist(p.RefPoint);
                    if (d >= bestD) continue;
                    if (!p.Face.Contains(c + new V2(hw, hh)) || !p.Face.Contains(c + new V2(-hw, hh)) || !p.Face.Contains(c + new V2(hw, -hh)) || !p.Face.Contains(c + new V2(-hw, -hh))) continue;
                    if (near.Any(q => Math.Abs(q.X - x) <= hw + u && Math.Abs(q.Y - y) <= hh + u)) continue;
                    best = c; bestD = d;
                }
            return best;
        }

        // Drafted station for an L/4 value from the settings table; the exact L/4 when the table has no step for it.
        public static double BendStation(double quarterIn, CrankSettings s)
        {
            if (s.BendRoundToIn > 0) return Math.Floor(quarterIn / s.BendRoundToIn + 0.5 + 1e-3) * s.BendRoundToIn;   // a tie goes up
            foreach (var step in s.BendStationTable ?? new double[0][])
                if (step != null && step.Length == 2 && quarterIn <= step[0]) return step[1];
            return quarterIn;
        }

        // Tries bar lines 1 in apart, nearest the current one first; the first whose bars all pass validation replaces the span.
        static void MoveToFit(Model m, SpanResult r, CrankSettings s, double u)
        {
            Face f = r.Owner.Face;
            G.Extent(f.Poly, r.V, out double lo, out double hi);
            double start = r.C.Dot(r.V);
            var offsets = new List<double>();
            for (double v = lo + u; v < hi - u / 2; v += u) offsets.Add(v - start);
            foreach (double off in offsets.OrderBy(x => Math.Abs(x)))
            {
                V2 cc = r.C + r.V * off;
                if (!f.Contains(cc)) continue;
                var cand = Evaluate(m, f, cc, r.D, r.V, r.Dir, s, u);
                if (cand.Type != SpanType.Crank || !string.Equals(cand.Support1, r.Support1) || !string.Equals(cand.Support2, r.Support2)) continue;
                cand.Owner = r.Owner;
                cand.Shift = r.Shift + off;
                MakeBars(m, cand, s, u);
                if (!cand.Eligible) continue;
                cand.Reason = $"bar line moved {off / u:0.#} in to fit; " + cand.Reason;
                r.Owner.Spans[r.Owner.Spans.IndexOf(r)] = cand;
                return;
            }
        }

        // When bars extended through an edge strip or band are rejected, retry them ending at the span's own supports.
        static void MakeBarsOrRollBack(Model m, SpanResult r, CrankSettings s, double u)
        {
            MakeBars(m, r, s, u);
            if (r.Eligible) return;
            if (r.Edge1 == null && r.Edge2 == null && r.Band1 == null && r.Band2 == null)
            {
                if (s.MoveBarsToFit) MoveToFit(m, r, s, u);
                return;
            }
            string rejected = r.Reason;
            if (r.Edge1 != null || r.Band1 != null) r.Beyond1 = "CONT";
            if (r.Edge2 != null || r.Band2 != null) r.Beyond2 = "CONT";
            r.Edge1 = r.Edge2 = r.Band1 = r.Band2 = null;
            r.Reason = "";
            MakeBars(m, r, s, u);
            r.Reason = "continuation rolled back (" + rejected + "); " + r.Reason;
        }

        const double BandClearanceIn = 14.0;   // the pair, an extra bar and the bend dimension all stay off a concealed beam

        // Evaluate the bar line through c; if it would run along a beam/column beyond a support,
        // shift it sideways in steps (span type never changes; positions next to exterior avoided).
        static SpanResult PlaceSpan(Model m, Face f, V2 c, V2 d, V2 v, string dir, CrankSettings s, double u)
        {
            foreach (var rect in m.AvoidBands)
            {
                V2 along = (rect[1] - rect[0]).Unit(), across = (rect[3] - rect[0]).Unit(), mid = (rect[0] + rect[2]) * 0.5;
                if (Math.Abs(along.Dot(d)) < 0.9 || !f.Contains(mid)) continue;
                double t = (c - mid).Dot(across), need = (rect[3] - rect[0]).Len / 2 + BandClearanceIn * u;
                if (Math.Abs(t) >= need) continue;
                V2 near = c + across * ((t >= 0 ? need : -need) - t), far = c + across * ((t >= 0 ? -need : need) - t);
                if (f.Contains(near)) c = near; else if (f.Contains(far)) c = far;
            }
            var bas = Evaluate(m, f, c, d, v, dir, s, u);
            if (bas.Clear || bas.Type == SpanType.Skip) return bas;
            G.Extent(f.Poly, v, out double lo, out double hi);
            double half = (hi - lo) / 2, step = s.LateralShiftStepIn * u;
            SpanResult best = null; int bestExt = int.MaxValue; double bestOff = double.MaxValue;
            for (int k = 1; k < 40; k++)
                foreach (int sg in new[] { -1, 1 })
                {
                    double off = sg * k * step;
                    if (Math.Abs(off) > 0.8 * half) continue;
                    V2 cc = c + v * off;
                    if (!f.Contains(cc)) continue;
                    var cand = Evaluate(m, f, cc, d, v, dir, s, u);
                    if (!cand.Clear || cand.Type != bas.Type) continue;
                    int ext = (cand.Beyond1 == "EXT" ? 1 : 0) + (cand.Beyond2 == "EXT" ? 1 : 0);
                    if (ext < bestExt || (ext == bestExt && Math.Abs(off) < Math.Abs(bestOff)))
                    { best = cand; bestExt = ext; bestOff = off; }
                }
            if (best == null)
            {
                if (s.KeepBarsWhenNoClearLine) return bas;   // the bars stop at the support, so what lies beyond it does not touch them
                bas.Type = SpanType.Skip;
                bas.Reason = "no clear bar position: at every tested offset the bar line runs along a beam/column beyond a support";
                return bas;
            }
            best.Shift = bestOff;
            return best;
        }

        static SpanResult Evaluate(Model m, Face f, V2 c, V2 d, V2 v, string dir, CrankSettings s, double u)
        {
            var r = new SpanResult { Dir = dir, D = d, V = v, C = c };
            if (!Chord(f.Poly, c, d, out double t1, out int e1, out double t2, out int e2))
            { r.Reason = "no chord through the bar line"; return r; }
            r.P1 = c + d * t1; r.P2 = c + d * t2; r.L = t2 - t1;
            r.Support1 = Support(m, f, r.P1, -d, e1, s, u, out r.W1);
            r.Support2 = Support(m, f, r.P2, d, e2, s, u, out r.W2);
            r.O1 = r.P1 - d * r.W1; r.O2 = r.P2 + d * r.W2;
            r.Beyond1 = Beyond(m, f, r.O1, -d, s, u, out r.End1, out r.Edge1);
            r.Beyond2 = Beyond(m, f, r.O2, d, s, u, out r.End2, out r.Edge2);
            // A strip too shallow to share keeps its own straight bars, so a straight neighbour stops at its beam.
            if (s.StraightBarsStripMinIn > 0 && IsStraightSpan(f, r.L, s, u))
            {
                double reach = (s.StraightBarsStripMinIn + s.MaxBeamWidthIn / 2 - 1) * u;
                if (r.Edge1 != null && (r.End1 - r.O1).Len <= reach) { r.Edge1 = null; r.Beyond1 = "CONT"; r.End1 = r.O1; }
                if (r.Edge2 != null && (r.End2 - r.O2).Len <= reach) { r.Edge2 = null; r.Beyond2 = "CONT"; r.End2 = r.O2; }
            }
            // A neighbour too short for cranks of its own does not stop a crank: the bar runs on to the neighbour's far support.
            if (s.CrankThroughNeighbourBelowIn > 0 && !IsStraightSpan(f, r.L, s, u))
            {
                if (r.Beyond1 == "CONT" && ThroughNeighbour(m, f, r.O1, -d, s, u, out V2 end1, out Face g1)) { r.Beyond1 = "THROUGH"; r.End1 = end1; r.Edge1 = g1; }
                if (r.Beyond2 == "CONT" && ThroughNeighbour(m, f, r.O2, d, s, u, out V2 end2, out Face g2)) { r.Beyond2 = "THROUGH"; r.End2 = end2; r.Edge2 = g2; }
            }
            bool Blocks(string beyond) => beyond.StartsWith("OTHER") && !(s.BarsMayRunThroughColumns && beyond == "OTHER:COLUMN");
            r.Clear = !Blocks(r.Beyond1) && !Blocks(r.Beyond2);

            bool Ok(string x) => x == "BEAM" || x == "WALL" || x == "COLUMN";
            double tol = s.SnapToleranceIn * u;
            if (r.L < s.MinSpanIn * u - tol) r.Reason = $"span {r.L / u:0.##} in < {s.MinSpanIn} in";
            else if (Ok(r.Support1) && Ok(r.Support2)) r.Type = SpanType.Crank;
            // Straight bars do not bend at a support, so a slab edge or opening edge can end them.
            else if (IsStraightSpan(f, r.L, s, u) && (Ok(r.Support1) || r.Support1 == "FREE" || r.Support1.StartsWith("NONE(OPENING")) && (Ok(r.Support2) || r.Support2 == "FREE" || r.Support2.StartsWith("NONE(OPENING"))) r.Type = SpanType.Crank;
            else r.Reason = $"end not supported ({r.Support1} / {r.Support2}); cranks need a support at both ends";
            return r;
        }

        static Face FaceAt(Model m, V2 q, Face self)
        {
            foreach (var f in m.Faces)
                if (f != self && f.Cls != FaceClass.Outer && f.Contains(q)) return f;
            return null;
        }

        // What lies past an end's outer point: EXT (outside the slab), CONT (slab continues),
        // OPENING, EDGE (shallow strip then outside: bars continue to 'end'), or OTHER:<class>.
        static string Beyond(Model m, Face f, V2 outer, V2 d, CrankSettings s, double u, out V2 end, out Face edge)
        {
            end = outer; edge = null;
            double snap = s.SnapToleranceIn * u;
            V2 q = outer + d * (2 * snap);
            var g = FaceAt(m, q, f);
            if (g == null) return "EXT";
            if (g.Cls == FaceClass.Opening) return "OPENING";
            if (g.Cls != FaceClass.Slab) return "OTHER:" + g.Cls.ToString().ToUpperInvariant();
            if (Chord(g.Poly, q, d, out _, out _, out double t2, out int e2) && t2 + 2 * snap <= s.EdgeStripMaxDepthIn * u + snap)
            {
                V2 far = q + d * t2;
                Support(m, g, far, d, e2, s, u, out double w);
                if (FaceAt(m, far + d * (w + 2 * snap), g) == null) { end = far + d * w; edge = g; return "EDGE"; }
            }
            return "CONT";
        }

        static bool ThroughNeighbour(Model m, Face f, V2 outer, V2 d, CrankSettings s, double u, out V2 end, out Face neighbour)
        {
            end = outer; neighbour = null;
            double snap = s.SnapToleranceIn * u;
            V2 q = outer + d * (2 * snap);
            var g = FaceAt(m, q, f);
            if (g == null || g.Cls != FaceClass.Slab) return false;
            if (!Chord(g.Poly, q, d, out _, out _, out double t2, out int e2) || t2 + 2 * snap > s.CrankThroughNeighbourBelowIn * u + snap) return false;
            // Only a neighbour lying across the panel's whole width: a small one beside it leaves the bars nothing to serve.
            V2 v = new V2(-d.Y, d.X);
            G.Extent(f.Poly, v, out double f0, out double f1);
            G.Extent(g.Poly, v, out double g0, out double g1);
            if (Math.Min(f1, g1) - Math.Max(f0, g0) < 0.9 * (f1 - f0)) return false;
            V2 far = q + d * t2;
            Support(m, g, far, d, e2, s, u, out double w);
            end = far + d * w; neighbour = g;
            return true;
        }

        static string DirOf(V2 d, Face g) => Math.Abs(d.Dot(g.Ex)) > 0.9 ? "X" : "Y";

        static bool SameBand(Face a, Face b, V2 v, double tol)
        {
            G.Extent(a.Poly, v, out double a0, out double a1);
            G.Extent(b.Poly, v, out double b0, out double b1);
            return Math.Abs(a0 - b0) <= tol && Math.Abs(a1 - b1) <= tol;
        }

        // Edge strips and narrow bands. Longer spans claim continuations first; a span that is already
        // covered never extends, and a span never covers a longer one. Returns claimed spans and their claimant;
        // BuildPanels settles each claim after the claimant's bars have been validated.
        static Dictionary<SpanResult, SpanResult> Continuations(Model m, List<SpanResult> spans, CrankSettings s, double u)
        {
            double snap = s.SnapToleranceIn * u, tol = s.BandToleranceIn * u;
            var consumed = new Dictionary<SpanResult, SpanResult>();
            SpanResult SpanOf(Face g, V2 d) => spans.FirstOrDefault(x => x.Owner.Face == g && x.Dir == DirOf(d, g));
            bool CanCover(SpanResult owner, SpanResult gs) => gs != null && gs != owner && !consumed.ContainsKey(gs) && gs.L <= owner.L + snap;

            foreach (var sp in spans.Where(x => x.Type == SpanType.Crank).OrderByDescending(x => x.L).ToList())
            {
                if (consumed.ContainsKey(sp)) continue;
                foreach (var e in new[] { sp.Edge1, sp.Edge2 })
                    if (e != null) { var gs = SpanOf(e, sp.D); if (CanCover(sp, gs)) consumed[gs] = sp; }

                G.Extent(sp.Owner.Face.Poly, sp.V, out double lo, out double hi);
                if (hi - lo > s.EdgeStripMaxDepthIn * u + snap) continue;
                foreach (int end in new[] { 2, 1 })
                {
                    int sgn = end == 2 ? 1 : -1;
                    if ((end == 2 ? sp.Beyond2 : sp.Beyond1) != "CONT") continue;
                    V2 o = end == 2 ? sp.O2 : sp.O1;
                    var g = FaceAt(m, o + sp.D * (sgn * 2 * snap), sp.Owner.Face);
                    if (g == null || g.Cls != FaceClass.Slab || !SameBand(sp.Owner.Face, g, sp.V, tol)) continue;
                    var gs = SpanOf(g, sp.D);
                    if (!CanCover(sp, gs) || gs.L <= 0) continue;
                    bool fwd = (gs.O2 - o).Dot(sp.D * sgn) > 0;
                    if ((fwd ? gs.Beyond2 : gs.Beyond1) != "EXT") continue;
                    if (end == 2) { sp.Beyond2 = "BAND"; sp.End2 = fwd ? gs.O2 : gs.O1; sp.Band2 = g; }
                    else { sp.Beyond1 = "BAND"; sp.End1 = fwd ? gs.O2 : gs.O1; sp.Band1 = g; }
                    consumed[gs] = sp;
                }
            }
            return consumed;
        }

        static void MakeBars(Model m, SpanResult r, CrankSettings s, double u)
        {
            V2 d = r.D, c = r.C, vv = r.V * s.JogSense;
            if (s.JogFlipWhenOtherSpanOverIn > 0 && r.Owner.Spans.Any(x => x != r && x.L > s.JogFlipWhenOtherSpanOverIn * u)) vv = -vv;
            V2 On(V2 p, double off) => c + d * (p - c).Dot(d) + vv * off;

            double qa, qb;
            if (string.Equals(s.SpanConvention, "Centerline", StringComparison.OrdinalIgnoreCase))
            {
                double lc = r.L + r.W1 / 2 + r.W2 / 2;
                r.Quarter = lc / 4; qa = lc / 4 - r.W1 / 2; qb = lc / 4 - r.W2 / 2;
            }
            else { r.Quarter = r.L / 4; qa = qb = r.L / 4; }
            if ((s.BendStationTable?.Length ?? 0) > 0 || s.BendRoundToIn > 0)
            {
                qa = BendStation(qa / u, s) * u; qb = BendStation(qb / u, s) * u;
            }
            if (r.StationCap > 0) { qa = Math.Min(qa, r.StationCap); qb = Math.Min(qb, r.StationCap); }
            double run = s.BendRunIn * u, jog = s.JogOffsetIn * u, h = s.CrankedBarSpacingIn * u / 2, a0 = jog - h;
            if (run >= Math.Min(qa, qb)) { run = Math.Min(qa, qb) / 2; r.Reason = "bend run reduced to fit L/4; "; }
            double Start(double q) => s.BendAnchor.Equals("Start", StringComparison.OrdinalIgnoreCase) ? q
                                    : s.BendAnchor.Equals("Middle", StringComparison.OrdinalIgnoreCase) ? q - run / 2 : q - run;
            r.BendStartA = Start(qa); r.BendEndA = r.BendStartA + run;
            r.BendStartB = Start(qb); r.BendEndB = r.BendStartB + run;

            V2 a = (r.Beyond1 == "EDGE" || r.Beyond1 == "BAND" || r.Beyond1 == "THROUGH") ? r.End1 : r.O1;
            V2 b = (r.Beyond2 == "EDGE" || r.Beyond2 == "BAND" || r.Beyond2 == "THROUGH") ? r.End2 : r.O2;
            V2 aS = r.P1 + d * r.BendStartA, aE = r.P1 + d * r.BendEndA;
            V2 bS = r.P2 - d * r.BendStartB, bE = r.P2 - d * r.BendEndB;
            V2 anchorA = r.P1 + d * qa, anchorB = r.P2 - d * qb;         // the L/4 points

            // Continuity: at a support shared with a neighbour, when both spans are long enough, the bar that
            // starts there begins inside the neighbour at the neighbour's L/4. Its far end is unchanged.
            V2 aStart = a, bStart = b; bool cont1 = false, cont2 = false;
            if (s.ContinuityAtSupports && r.L >= s.ContinuityMinSpanIn * u - s.SnapToleranceIn * u)
            {
                double snap0 = s.SnapToleranceIn * u;
                foreach (int end in new[] { 1, 2 })
                {
                    if ((end == 1 ? r.Beyond1 : r.Beyond2) != "CONT") continue;
                    V2 dir = end == 1 ? -d : d, o = end == 1 ? r.O1 : r.O2, q0 = o + dir * (2 * snap0);
                    var g = FaceAt(m, q0, r.Owner.Face);
                    if (g == null || g.Cls != FaceClass.Slab) continue;
                    if (!Chord(g.Poly, q0, dir, out _, out _, out double tn, out _)) continue;
                    double ln = tn + 2 * snap0;
                    if (ln < s.ContinuityMinSpanIn * u - snap0) continue;
                    V2 start = o + dir * (BendStation(ln / 4 / u, s) * u);
                    if (end == 1) { aStart = start; r.Nb1 = g; cont1 = true; } else { bStart = start; r.Nb2 = g; cont2 = true; }
                }
            }
            string second = s.SecondBarLinetype ?? "";
            bool straight = IsStraightSpan(r.Owner.Face, r.L, s, u) ||
                            (s.InteriorStripsStraight && r.Owner.Face.ShortSide <= (s.EdgeStripMaxDepthIn + s.SnapToleranceIn) * u && r.Beyond1 == "CONT" && r.Beyond2 == "CONT");
            bool parallel = string.Equals(s.JogPattern, "Parallel", StringComparison.OrdinalIgnoreCase);
            V2 lp = new V2(-d.Y, d.X) * s.JogSense;
            V2 OnP(V2 p, double off) => c + d * (p - c).Dot(d) + lp * off;
            double pa = (jog + 2 * h) / 2, pb = pa - jog;                // bar A runs at pa then pb; bar B is the same, one spacing over
            if (straight)
            {
                r.Bars.Add(new Bar { Kind = "STRAIGHT", Pts = new List<V2> { OnP(a, h), OnP(b, h) } });
                r.Bars.Add(new Bar { Kind = "STRAIGHT", Pts = new List<V2> { OnP(a, -h), OnP(b, -h) } });
            }
            else if (parallel)
            {
                r.Bars.Add(new Bar { Kind = "CRANK", Pts = new List<V2> { OnP(aStart, pa), OnP(aS, pa), OnP(aE, pb), OnP(b, pb) }, Linetype = second });
                r.Bars.Add(new Bar { Kind = "CRANK", Pts = new List<V2> { OnP(bStart, pa - 2 * h), OnP(bS, pa - 2 * h), OnP(bE, pb - 2 * h), OnP(a, pb - 2 * h) }, Linetype = second });
            }
            else
            {
                r.Bars.Add(new Bar { Kind = "CRANK", Pts = new List<V2> { On(aStart, a0), On(aS, a0), On(aE, -h), On(b, -h) }, Linetype = second });
                r.Bars.Add(new Bar { Kind = "CRANK", Pts = new List<V2> { On(bStart, -a0), On(bS, -a0), On(bE, h), On(a, h) }, Linetype = second });
            }
            bool withoutCont = string.Equals(s.ExtraBarsAt, "EndsWithoutContinuity", StringComparison.OrdinalIgnoreCase);
            bool atOpenings = string.Equals(s.ExtraBarsAt, "ExteriorAndOpenings", StringComparison.OrdinalIgnoreCase);
            bool WantsExtra(string beyond, bool cont) => withoutCont ? !cont : (beyond == "EXT" || beyond == "EDGE" || (atOpenings && beyond == "OPENING"));
            // The bar line may miss an opening that lies along only part of the panel's side.
            bool OpeningAlongSide(V2 o, V2 dir)
            {
                G.Extent(r.Owner.Face.Poly, r.V, out double lo, out double hi);
                for (int i = 1; i <= 9; i++)
                {
                    V2 q = o + r.V * (lo + (hi - lo) * i / 10 - o.Dot(r.V)) + dir * (2 * s.SnapToleranceIn * u);
                    if (FaceAt(m, q, r.Owner.Face)?.Cls == FaceClass.Opening) return true;
                }
                return false;
            }
            bool x1 = WantsExtra(r.Beyond1, cont1) || (atOpenings && OpeningAlongSide(r.O1, -d)) || r.ForceExtra1;
            bool x2 = WantsExtra(r.Beyond2, cont2) || (atOpenings && OpeningAlongSide(r.O2, d)) || r.ForceExtra2;
            if (s.AddExtraBarsAtDiscontinuousEnds && parallel && !straight)
            {
                // The sample's extras stop at the start of the jog, on fixed lines beside the pair.
                if (x1) r.Bars.Add(new Bar { Kind = "EXTRA", Pts = new List<V2> { OnP(a, pa - s.ParallelExtraOffset1In * u), OnP(aS, pa - s.ParallelExtraOffset1In * u) }, Linetype = second });
                if (x2) r.Bars.Add(new Bar { Kind = "EXTRA", Pts = new List<V2> { OnP(b, pb - 2 * h + s.ParallelExtraOffset2In * u), OnP(bS, pb - 2 * h + s.ParallelExtraOffset2In * u) }, Linetype = second });
            }
            else if (s.AddExtraBarsAtDiscontinuousEnds && !straight)
            {
                // Extra bars run from the support's outer face to the L/4 point.
                double e = h + s.ExtraBarOffsetIn * u;
                string extraLine = s.ExtraBarsSolid ? "" : second;
                if (x1) r.Bars.Add(new Bar { Kind = "EXTRA", Pts = new List<V2> { On(a, e), On(anchorA, e) }, Linetype = extraLine });
                if (x2) r.Bars.Add(new Bar { Kind = "EXTRA", Pts = new List<V2> { On(b, -e), On(anchorB, -e) }, Linetype = extraLine });
            }

            // Every complete segment must stay inside the permitted regions (not just sample points).
            double snap = s.SnapToleranceIn * u;
            // A rejected crank skips the span. A rejected extra bar is dropped: the extra is optional, the cranks are not.
            foreach (var bar in r.Bars.ToList())
                for (int i = 0; i + 1 < bar.Pts.Count; i++)
                    if (!SegmentAllowed(m, r, bar.Pts[i], bar.Pts[i + 1], snap, s.EndOverhangToleranceIn * u, i == 0, i == bar.Pts.Count - 2, out V2 at))
                    {
                        if (bar.Kind == "EXTRA")
                        {
                            r.Bars.Remove(bar);
                            r.Reason += $"extra bar omitted, it would leave the panel near {at}; ";
                            break;
                        }
                        r.Bars.Clear();
                        r.Reason += $"a bar segment leaves the panel/support near {at} (notch, hole or narrow panel); span skipped";
                        return;
                    }
            r.Reason += straight ? "straight" : "crank";
        }

        // Split the segment at every crossing with a face boundary and test each piece (slivers shorter than
        // the snap tolerance are ignored; a bar's first/last piece may overhang by up to endTol). Within the panel's
        // span interval a piece must lie in the panel itself; beyond it (support extensions) it may lie in a
        // beam/wall strip, a column, or the edge strip / band panel the bars were extended through.
        public static bool SegmentAllowed(Model m, SpanResult r, V2 a, V2 b, double snap, double endTol, bool isStart, bool isEnd, out V2 at)
        {
            at = a;
            V2 ab = b - a; double len = ab.Len;
            if (len <= 1e-9) return true;
            V2 nrm = new V2(-ab.Y / len, ab.X / len);
            var ts = new List<double> { 0, 1 };
            foreach (var e in m.Edges)
                if (G.Intersect(a, b, e.A, e.B, out double t, out double w) && t > 0 && t < 1 && w >= -1e-9 && w <= 1 + 1e-9) ts.Add(t);
            ts.Sort();
            double lo = (r.P1 - r.C).Dot(r.D), hi = (r.P2 - r.C).Dot(r.D);
            for (int i = 0; i + 1 < ts.Count; i++)
            {
                double piece = (ts[i + 1] - ts[i]) * len;
                if (piece <= snap) continue;                                   // numerical sliver at a boundary
                if (((i == 0 && isStart) || (i + 2 == ts.Count && isEnd)) && piece <= endTol) continue; // tiny end overhang
                V2 q = a + ab * ((ts[i] + ts[i + 1]) / 2);
                double along = (q - r.C).Dot(r.D);
                bool inPanelRange = along > lo + snap && along < hi - snap;
                if (!(Permitted(m, r, q, inPanelRange) || Permitted(m, r, q + nrm * snap, inPanelRange) || Permitted(m, r, q - nrm * snap, inPanelRange)))
                { at = q; return false; }
            }
            return true;
        }

        static bool Permitted(Model m, SpanResult r, V2 q, bool inPanelRange)
        {
            if (r.Owner.Face.Contains(q)) return true;
            if (inPanelRange) return false;
            foreach (var f in m.Faces)
            {
                bool allowed = f.Cls == FaceClass.Strip || f.Cls == FaceClass.Column ||
                               f == r.Edge1 || f == r.Edge2 || f == r.Band1 || f == r.Band2 || f == r.Nb1 || f == r.Nb2 || r.RunPanels.Any(x => x.Face == f);
                if (allowed && f.Contains(q)) return true;
            }
            return false;
        }

        static V2 InteriorPoint(Face f)
        {
            // Midpoint of the longest interior chord on a few scan lines across the panel.
            G.Extent(f.Poly, f.Ey, out double lo, out double hi);
            V2 best = f.Centroid; double bestLen = -1;
            foreach (int i in new[] { 5, 4, 6, 3, 7, 2, 8, 1, 9 })   // middle first; ties keep the middle
            {
                double y = lo + (hi - lo) * i / 10.0;
                V2 o = f.Ey * y;
                var ts = new List<double>();
                foreach (var ring in new[] { f.Poly }.Concat(f.Holes))
                    for (int e = 0; e < ring.Count; e++)
                        if (G.Intersect(o, o + f.Ex, ring[e], ring[(e + 1) % ring.Count], out double t, out double w) && w >= 0 && w < 1)
                            ts.Add(t);
                ts.Sort();
                for (int j = 0; j + 1 < ts.Count; j += 2)
                    if (ts[j + 1] - ts[j] > bestLen) { bestLen = ts[j + 1] - ts[j]; best = o + f.Ex * ((ts[j] + ts[j + 1]) / 2); }
            }
            return best;
        }

        // Chord through p along d: nearest boundary hits on each side, with the edge index hit.
        static bool Chord(IList<V2> poly, V2 p, V2 d, out double t1, out int e1, out double t2, out int e2)
        {
            t1 = double.MinValue; t2 = double.MaxValue; e1 = e2 = -1;
            double s1 = 0, s2 = 0;
            for (int i = 0; i < poly.Count; i++)
            {
                V2 a = poly[i], b = poly[(i + 1) % poly.Count];
                if (!G.Intersect(p, p + d, a, b, out double t, out double w) || w < -1e-9 || w > 1 + 1e-9) continue;
                double sharp = Math.Abs((b - a).Unit().Cross(d));
                if (t < 0 && (t > t1 + 1e-7 || (Math.Abs(t - t1) <= 1e-7 && sharp > s1))) { t1 = t; e1 = i; s1 = sharp; }
                if (t > 0 && (t < t2 - 1e-7 || (Math.Abs(t - t2) <= 1e-7 && sharp > s2))) { t2 = t; e2 = i; s2 = sharp; }
            }
            return e1 >= 0 && e2 >= 0;
        }

        static string RegionAt(Model m, V2 q, Face self)
        {
            foreach (var f in m.Faces)
                if (f != self && f.Cls != FaceClass.Outer && f.Contains(q))
                    return f.Cls == FaceClass.Strip ? f.StripKind : f.Cls.ToString().ToUpperInvariant();
            return "FREE";
        }

        // Support across a panel edge: pair the edge with a parallel face 3..18 in away.
        static string Support(Model m, Face f, V2 p, V2 d, int ei, CrankSettings s, double u, out double width)
        {
            width = 0;
            double snap = s.SnapToleranceIn * u;
            V2 a = f.Poly[ei], b = f.Poly[(ei + 1) % f.Poly.Count];
            V2 t = (b - a).Unit(); double tl = a.Dist(b);
            V2 n = new V2(t.Y, -t.X); if (n.Dot(d) < 0) n = -n;
            double cosd = Math.Abs(n.Dot(d));
            if (cosd < 0.2) return "OBLIQUE";
            double tp = (p - a).Dot(t);
            double bestOff = -1; int bestRank = int.MaxValue;
            foreach (var e in m.Edges)
            {
                V2 ev = e.B - e.A; double el = ev.Len;
                if (el <= snap || Math.Abs(t.Cross(ev * (1 / el))) > 0.035) continue;
                double off = (e.A - a).Dot(n);
                if (off < s.MinBeamWidthIn * u || off > s.MaxBeamWidthIn * u) continue;
                double s0 = Math.Min((e.A - a).Dot(t), (e.B - a).Dot(t)), s1 = Math.Max((e.A - a).Dot(t), (e.B - a).Dot(t));
                if (Math.Min(s1, tl) - Math.Max(s0, 0) <= snap) continue;
                int rank = (s0 - snap <= tp && tp <= s1 + snap) ? 0 : 1;
                if (rank < bestRank || (rank == bestRank && off < bestOff)) { bestRank = rank; bestOff = off; }
            }
            if (bestOff > 0)
            {
                double w = bestOff / cosd;
                string r = RegionAt(m, p + d * (w / 2), f);
                if (r == "BEAM" || r == "WALL" || r == "COLUMN") { width = w; return r; }
                return "NONE(" + r + ")";
            }
            string next = RegionAt(m, p + d * (2 * snap), f);
            if (next == "COLUMN")
            {
                double best = double.MaxValue;
                foreach (var e in m.Edges)
                    if (G.Intersect(p, p + d, e.A, e.B, out double tt, out double ww) && tt > snap && ww >= 0 && ww <= 1)
                        best = Math.Min(best, tt);
                if (best < double.MaxValue) { width = best; return "COLUMN"; }
            }
            return next == "FREE" ? "FREE" : "NONE(" + next + ")";
        }
    }

    // ------------------------------------------------------------------ learning conventions from a reference

    // Reads how a completed reference area was detailed and returns settings to detail the exercise the same way.
    // It learns conventions only: pattern, bend position by span, when bars stay straight, labels by span.
    // It never copies a bar's coordinates, so the result carries to a plan that differs from the reference.
    public static class StyleLearner
    {
        public static List<List<V2>> Chain(IEnumerable<List<V2>> curves, double tol)
        {
            var pieces = curves.Where(c => c.Count >= 2).Select(c => c.ToList()).ToList();
            bool merged = true;
            while (merged)
            {
                merged = false;
                for (int i = 0; i < pieces.Count && !merged; i++)
                    for (int j = i + 1; j < pieces.Count && !merged; j++)
                    {
                        var p = pieces[i]; var q = pieces[j]; List<V2> c = null;
                        if (p[p.Count - 1].Dist(q[0]) < tol) c = p.Concat(q.Skip(1)).ToList();
                        else if (q[q.Count - 1].Dist(p[0]) < tol) c = q.Concat(p.Skip(1)).ToList();
                        else if (p[0].Dist(q[0]) < tol) c = Enumerable.Reverse(p).Concat(q.Skip(1)).ToList();
                        else if (p[p.Count - 1].Dist(q[q.Count - 1]) < tol) c = p.Concat(Enumerable.Reverse(q).Skip(1)).ToList();
                        if (c != null) { pieces[i] = c; pieces.RemoveAt(j); merged = true; }
                    }
            }
            return pieces.Select(Straighten).ToList();
        }

        static List<V2> Straighten(List<V2> pts)
        {
            var r = new List<V2> { pts[0] };
            for (int i = 1; i + 1 < pts.Count; i++)
            {
                V2 u = (pts[i] - r[r.Count - 1]).Unit(), w = (pts[i + 1] - pts[i]).Unit();
                if (Math.Abs(u.Cross(w)) > 0.02) r.Add(pts[i]);
            }
            r.Add(pts[pts.Count - 1]);
            return r;
        }

        static double Median(List<double> l) { var o = l.OrderBy(x => x).ToList(); return o.Count == 0 ? 0 : o[o.Count / 2]; }

        public static CrankSettings Learn(InputModel reference, List<List<V2>> curves, List<(V2 At, string Text)> texts, List<(V2 A, V2 B, double RotDeg, string Text)> dims, CrankSettings baseSettings, List<string> log)
        {
            var opts = new JsonSerializerOptions();
            var s = JsonSerializer.Deserialize<CrankSettings>(JsonSerializer.Serialize(baseSettings, opts), opts);
            var probe = JsonSerializer.Deserialize<CrankSettings>(JsonSerializer.Serialize(baseSettings, opts), opts);
            probe.ConcealedBeamSpanIn = 0; probe.ReviewSmallPanelMaxSpanIn = 0; probe.AddAnnotations = false; probe.StraightBarsAcrossNeighbours = false;
            probe.AutoConfirmSmallCellsWhenOpeningsMarked = true; probe.LearnFromReference = false;
            var m = Pipeline.Run(reference, probe);
            if (m.Fatal != null) { log.Add("Reference could not be read: " + m.Fatal); return s; }
            double u = reference.UnitsPerInch;
            var runs = Chain(curves, 0.3 * u);

            var startErr = new List<double>(); var endErr = new List<double>(); var stationPairs = new List<(double Q, double S0, double S1)>();
            int parallel = 0, mirrored = 0, jogged = 0;
            var contEnds = new List<(double L, bool Continued)>(); var flips = new List<(bool Flipped, double Other)>();
            var spanKinds = new List<(Panel P, SpanResult Sp, bool Crank, bool Straight)>();
            foreach (var p in m.Panels.Where(x => x.Face.Cls == FaceClass.Slab))
                foreach (var sp in p.Spans.Where(x => x.L > 0))
                {
                    V2 lat = new V2(-sp.D.Y, sp.D.X);
                    G.Extent(p.Face.Poly, lat, out double c0, out double c1);
                    double lo = sp.P1.Dot(sp.D), hi = sp.P2.Dot(sp.D);
                    int? s1 = null, s2 = null; int nStraight = 0; bool crank = false;
                    foreach (var r in runs)
                    {
                        if (Math.Abs((r[r.Count - 1] - r[0]).Unit().Dot(sp.D)) < 0.95) continue;
                        if (r.Count == 4 && p.Face.Contains((r[1] + r[2]) * 0.5))
                        {
                            double mid = ((r[1] + r[2]) * 0.5).Dot(sp.D);
                            bool fromP1 = mid - lo <= hi - mid;
                            var o = r.ToList();
                            if ((fromP1 && o[0].Dot(sp.D) > mid) || (!fromP1 && o[0].Dot(sp.D) < mid)) o.Reverse();
                            double St(V2 q) => fromP1 ? q.Dot(sp.D) - lo : hi - q.Dot(sp.D);
                            double a = St(o[1]), b = St(o[2]), dl = (o[2] - o[1]).Dot(lat);
                            if (Math.Abs(dl) < 2 * u) continue;
                            crank = true; jogged++;
                            startErr.Add(a - sp.L / 4); endErr.Add(b - sp.L / 4); stationPairs.Add((sp.L / 4 / u, a / u, b / u));
                            // The slope of the jog along the span, seen from each bar's own support.
                            int sense = Math.Sign(dl) * Math.Sign((o[2] - o[1]).Dot(sp.D)) * (fromP1 ? 1 : -1);
                            if (fromP1) s1 = sense; else s2 = sense;
                            double past = -St(o[0]);
                            double w = fromP1 ? sp.W1 : sp.W2;
                            // Only where slab carries on beyond the support: running through an edge strip is not continuity.
                            if ((fromP1 ? sp.Beyond1 : sp.Beyond2) == "CONT") contEnds.Add((sp.L / u, past > w + 6 * u));
                            if (fromP1) flips.Add(((o[2] - o[1]).Dot(sp.V) > 0, p.Spans.Where(x => x != sp).Select(x => x.L / u).DefaultIfEmpty(0).Max()));
                        }
                        else if (r.Count == 2)
                        {
                            double l0 = r[0].Dot(lat); if (l0 <= c0 || l0 >= c1) continue;
                            double a0 = Math.Min(r[0].Dot(sp.D), r[1].Dot(sp.D)), b0 = Math.Max(r[0].Dot(sp.D), r[1].Dot(sp.D));
                            if (Math.Min(b0, hi) - Math.Max(a0, lo) >= 0.5 * sp.L) nStraight++;
                        }
                    }
                    if (s1.HasValue && s2.HasValue) { if (s1 == -s2) mirrored++; else parallel++; }
                    spanKinds.Add((p, sp, crank, !crank && nStraight >= 2));
                }
            if (jogged == 0) { log.Add("Reference has no cranked bars to learn from; using the settings as they are."); return s; }

            s.JogPattern = parallel > mirrored ? "Parallel" : "Mirrored";
            double eStart = startErr.Select(Math.Abs).Average(), eEnd = endErr.Select(Math.Abs).Average(), eMid = startErr.Zip(endErr, (x, y) => Math.Abs((x + y) / 2)).Average();
            s.BendAnchor = eStart <= eEnd && eStart <= eMid ? "Start" : eEnd <= eMid ? "End" : "Middle";
            // Bend stations as the drafter chose them, by L/4, midway between measured values.
            var byQ = stationPairs.GroupBy(x => Math.Round(x.Q * 4) / 4).OrderBy(g => g.Key)
                .Select(g => (Q: g.Key, S: Median(g.Select(x => s.BendAnchor == "Start" ? x.S0 : s.BendAnchor == "End" ? x.S1 : (x.S0 + x.S1) / 2).ToList()))).ToList();
            var table = new List<double[]>();
            for (int i = 0; i < byQ.Count; i++) table.Add(new[] { i + 1 < byQ.Count ? (byQ[i].Q + byQ[i + 1].Q) / 2 : byQ[i].Q + 3, Math.Round(byQ[i].S * 4) / 4 });
            s.BendStationTable = table.ToArray();
            s.BendRoundToIn = 0;
            s.StraightBarsBelowSpanIn = 0;

            // Straight bars: whole panels first, then whatever span limit best explains the remaining directions.
            var bothStraight = spanKinds.GroupBy(x => x.P).Where(g => g.All(x => x.Straight)).Select(g => g.Key).ToList();
            double longMax = bothStraight.Select(x => x.Face.LongSide / u).DefaultIfEmpty(0).Max(), shortMax = bothStraight.Select(x => x.Face.ShortSide / u).DefaultIfEmpty(0).Max();
            bool crankInside = spanKinds.Any(x => x.Crank && x.P.Face.LongSide / u <= longMax + 0.05 && x.P.Face.ShortSide / u <= shortMax + 0.05);
            var known = spanKinds.Where(x => x.Crank || x.Straight).ToList();
            double bestT = 0; int bestScore = known.Count(x => x.Crank);
            foreach (double t in known.Select(x => x.Sp.L / u).Distinct().OrderBy(x => x))
            {
                int score = known.Count(x => x.Sp.L / u <= t + 0.05 ? x.Straight : x.Crank);
                if (score > bestScore) { bestScore = score; bestT = t; }
            }
            int panelScore = crankInside ? -1 : known.Count(x => (x.P.Face.LongSide / u <= longMax + 0.05 && x.P.Face.ShortSide / u <= shortMax + 0.05) ? x.Straight : x.Crank);
            if (panelScore >= bestScore) { s.StraightBarsMaxLongSideIn = longMax; s.StraightBarsMaxShortSideIn = shortMax; s.StraightBarsMaxSpanIn = 0; }
            else { s.StraightBarsMaxLongSideIn = 0; s.StraightBarsMaxShortSideIn = 0; s.StraightBarsMaxSpanIn = bestT; }

            // Continuity: the span limit that best explains which ends carry on into the next panel.
            double contT = double.MaxValue; int contBest = contEnds.Count(x => !x.Continued);
            foreach (double t in contEnds.Select(x => x.L).Distinct().OrderBy(x => x))
            {
                int score = contEnds.Count(x => (x.L >= t - 0.05) == x.Continued);
                if (score > contBest) { contBest = score; contT = t; }
            }
            s.ContinuityAtSupports = contT < double.MaxValue;
            if (s.ContinuityAtSupports) s.ContinuityMinSpanIn = contT;
            s.ExtraBarsAt = s.ContinuityAtSupports ? "EndsWithoutContinuity" : "DiscontinuousEnds";

            // Mirrored jogs: the perpendicular span above which the drafter reversed them.
            s.JogFlipWhenOtherSpanOverIn = 0;
            if (s.JogPattern == "Mirrored" && flips.Any(x => x.Flipped))
            {
                int flipBest = flips.Count(x => !x.Flipped);
                foreach (double t in flips.Select(x => x.Other).Distinct().OrderBy(x => x))
                {
                    int score = flips.Count(x => (x.Other > t + 0.05) == x.Flipped);
                    // On a tie keep the higher limit: the fewest bars are reversed on the evidence.
                    if (score > flipBest || (score == flipBest && s.JogFlipWhenOtherSpanOverIn > 0)) { flipBest = score; s.JogFlipWhenOtherSpanOverIn = t; }
                }
            }

            // A reference span above the concealed beam limit means its beam is drawn without dividing the panel.
            double maxSpan = spanKinds.Select(x => x.Sp.L / u).DefaultIfEmpty(0).Max();
            s.ConcealedBeamDrawOnly = s.ConcealedBeamSpanIn > 0 && maxSpan > s.ConcealedBeamSpanIn;
            s.ConcealedBeamBarsRunStraight = runs.Any(r => r.Count == 2 && r[0].Dist(r[1]) > s.ConcealedBeamSpanIn * u);

            // Labels the reference shows take over from the size rules: text by span, and centre text by panel.
            string Clean(string x) => Regex.Replace(x ?? "", @"\{\\H[^;]*;|\}|\\A1;", "");
            var spanLabels = new List<LabelRule>(); var panelLabels = new List<LabelRule>();
            foreach (var p in m.Panels.Where(x => x.Face.Cls == FaceClass.Slab))
            {
                var t = texts.FirstOrDefault(x => x.Text.Contains("@") && p.Face.Contains(x.At));
                if (t.Text != null) panelLabels.Add(new LabelRule { MinIn = p.Face.LongSide / u, MaxIn = p.Face.LongSide / u, Text = Clean(t.Text) });
                foreach (var sp in p.Spans.Where(x => x.L > 0))
                    foreach (var dm in dims.Where(x => x.Text != null && x.Text.Contains("@") && p.Face.Contains((x.A + x.B) * 0.5)))
                    {
                        V2 ax = (dm.B - dm.A).Unit();
                        if (Math.Abs(ax.Dot(sp.D)) > 0.9) spanLabels.Add(new LabelRule { MinIn = sp.L / u, MaxIn = sp.L / u, Text = Clean(dm.Text) });
                    }
            }
            if (spanLabels.Count + panelLabels.Count > 0)
            {
                s.BarSizes = new BarSizeRule[0];
                s.SpanLabels = Widen(spanLabels);
                s.PanelLabels = Widen(panelLabels);
                s.PanelLabelMaxLongSideIn = panelLabels.Select(x => x.MaxIn).DefaultIfEmpty(0).Max();
            }
            if (dims.Count > 0 && dims.Any(x => !(x.Text ?? "").Contains("@")))
            {
                string plain = dims.Where(x => !(x.Text ?? "").Contains("@")).GroupBy(x => x.Text ?? "").OrderByDescending(g => g.Count()).First().Key;
                if (string.IsNullOrEmpty(plain)) s.StationDimText = s.StationDimText1 = "";
            }
            log.Add($"Learned from the reference: {s.JogPattern} jogs ({parallel} parallel, {mirrored} mirrored spans); jog {s.BendAnchor} at L/4 (mean error start {eStart / u:0.##}, middle {eMid / u:0.##}, end {eEnd / u:0.##} in); {table.Count} bend stations; " +
                    $"straight bars: panels up to {s.StraightBarsMaxLongSideIn:0.#} x {s.StraightBarsMaxShortSideIn:0.#} in, spans up to {s.StraightBarsMaxSpanIn:0.#} in; continuity {(s.ContinuityAtSupports ? "from " + s.ContinuityMinSpanIn.ToString("0.#") + " in" : "off")}; concealed beam {(s.ConcealedBeamDrawOnly ? "drawn only" : "divides panels")}; {spanLabels.Count} span and {panelLabels.Count} panel labels.");
            return s;
        }

        // One label per measured size, each reaching halfway to the next, so a different span takes the nearest label.
        static LabelRule[] Widen(List<LabelRule> rules)
        {
            var o = rules.GroupBy(x => Math.Round(x.MinIn, 1)).OrderBy(g => g.Key).Select(g => (Key: g.Key, Text: g.GroupBy(x => x.Text).OrderByDescending(t => t.Count()).First().Key)).ToList();
            var r = new List<LabelRule>();
            for (int i = 0; i < o.Count; i++)
                r.Add(new LabelRule { MinIn = i == 0 ? 0 : (o[i - 1].Key + o[i].Key) / 2, MaxIn = i + 1 < o.Count ? (o[i].Key + o[i + 1].Key) / 2 - 0.11 : 100000, Text = o[i].Text });
            return r.ToArray();
        }
    }

    // ------------------------------------------------------------------ output and units (testable without AutoCAD)

    public interface IOutputSink
    {
        int EraseOwn(string kind);            // remove this plugin's previous output of a kind; returns count
        void AddBar(string tag, Bar bar);
        void AddAnnot(Annot annot);
    }

    public static class Generator
    {
        // Always replaces the previous output, even when no span qualifies (no stale bars remain).
        public static (int Removed, int Added) Apply(Model m, IOutputSink sink)
        {
            int removed = sink.EraseOwn("CRANK"), added = 0;
            foreach (var p in m.Panels)
                foreach (var sp in p.Spans)
                    for (int k = 0; k < sp.Bars.Count; k++)
                    { sink.AddBar($"{p.Id}-{sp.Dir}-{sp.Bars[k].Kind}-{k + 1}", sp.Bars[k]); added++; }
            foreach (var a in m.Annots) sink.AddAnnot(a);
            return (removed, added);
        }
    }

    public static class LayerRoles
    {
        public static Regex Glob(string pattern) =>
            new Regex("^" + Regex.Escape(pattern).Replace("\\*", ".*").Replace("\\?", ".") + "$", RegexOptions.IgnoreCase);

        // Role from the effective layer; if the layer has no role, a column block name (e.g. "Muz Mys col" on layer 0).
        // The plugin's own layers never have a role.
        public static Role? Resolve(string layer, string blockName, CrankSettings s)
        {
            if (layer.Equals(s.CrankLayer, StringComparison.OrdinalIgnoreCase) || layer.Equals(s.InspectLayer, StringComparison.OrdinalIgnoreCase) ||
                layer.Equals(s.ConcealedBeamLayer, StringComparison.OrdinalIgnoreCase)) return null;
            var order = new (Role role, string[] pats)[]
            {
                (Role.Opening, s.OpeningLayers), (Role.Column, s.ColumnLayers), (Role.Beam, s.BeamLayers),
                (Role.Wall, s.WallLayers), (Role.SlabEdge, s.SlabEdgeLayers),
            };
            foreach (var (role, pats) in order)
                if ((pats ?? new string[0]).Any(p => Glob(p).IsMatch(layer))) return role;
            if (!string.IsNullOrEmpty(blockName) && (s.ColumnBlockNames ?? new string[0]).Any(p => Glob(p).IsMatch(blockName))) return Role.Column;
            return null;
        }
    }

    public enum UnitStatus { Resolved, NeedsConfirmation }

    public static class UnitRules
    {
        public static readonly (string Keyword, double UnitsPerInch)[] Choices =
            { ("Inch", 1.0), ("Foot", 1.0 / 12), ("Millimeter", 25.4), ("Centimeter", 2.54), ("Meter", 0.0254) };

        // insunits = AutoCAD UnitsValue code (0 undefined, 1 inches, 2 feet, 4 mm, 5 cm, 6 m, 10 yards, 14 dm).
        // Display settings (LUNITS) are never used to assume a scale.
        public static UnitStatus Resolve(int insunits, int lunits, double? settingsUpi, double? confirmedUpi, out double upi, out string note)
        {
            if (settingsUpi.HasValue && settingsUpi.Value > 0) { upi = settingsUpi.Value; note = $"Units: settings UnitsPerInch = {upi}."; return UnitStatus.Resolved; }
            var known = new Dictionary<int, (double upi, string name)>
            {
                [1] = (1.0, "inches"), [2] = (1.0 / 12, "feet"), [4] = (25.4, "millimeters"), [5] = (2.54, "centimeters"),
                [6] = (0.0254, "meters"), [10] = (1.0 / 36, "yards"), [14] = (0.254, "decimeters"),
            };
            if (known.TryGetValue(insunits, out var k)) { upi = k.upi; note = $"Units: INSUNITS = {k.name}."; return UnitStatus.Resolved; }
            if (confirmedUpi.HasValue && confirmedUpi.Value > 0)
            { upi = confirmedUpi.Value; note = $"Units: INSUNITS not set; user confirmed {confirmedUpi.Value} drawing units per inch for this drawing."; return UnitStatus.Resolved; }
            upi = 0;
            note = $"Drawing units are not set (INSUNITS = {insunits}; LUNITS = {lunits} only controls display). Confirm the scale.";
            return UnitStatus.NeedsConfirmation;
        }
    }

    // ------------------------------------------------------------------ planar graph

    public sealed class Graph
    {
        readonly double snap;
        public readonly List<V2> Nodes = new List<V2>();
        readonly Dictionary<(long, long), List<int>> grid = new Dictionary<(long, long), List<int>>();
        public readonly Dictionary<(int, int), Role> Edges = new Dictionary<(int, int), Role>();

        public Graph(double snapTol) { snap = snapTol; }

        (long, long) Cell(V2 p) => ((long)Math.Floor(p.X / snap), (long)Math.Floor(p.Y / snap));

        public int Node(V2 p)
        {
            var c = Cell(p);
            int best = -1; double bd = snap;
            for (long i = -1; i <= 1; i++)
                for (long j = -1; j <= 1; j++)
                    if (grid.TryGetValue((c.Item1 + i, c.Item2 + j), out var list))
                        foreach (var id in list) { double dd = Nodes[id].Dist(p); if (dd <= bd) { bd = dd; best = id; } }
            if (best >= 0) return best;
            Nodes.Add(p);
            if (!grid.TryGetValue(c, out var l2)) grid[c] = l2 = new List<int>();
            l2.Add(Nodes.Count - 1);
            return Nodes.Count - 1;
        }

        public void Build(List<InSeg> segs)
        {
            var ends = segs.Select(sg => (Node(sg.A), Node(sg.B))).ToList();
            for (int i = 0; i < segs.Count; i++)
            {
                V2 a = Nodes[ends[i].Item1], b = Nodes[ends[i].Item2];
                var cuts = new List<(double t, V2 p)> { (0, a), (1, b) };
                for (int j = 0; j < segs.Count; j++)
                {
                    if (i == j) continue;
                    V2 c = Nodes[ends[j].Item1], d = Nodes[ends[j].Item2];
                    foreach (var q in new[] { c, d })
                        if (G.SegDist(q, a, b, out double t) <= snap && t > 0 && t < 1) cuts.Add((t, q));
                    if (G.Intersect(a, b, c, d, out double tt, out double uu) && tt > 1e-9 && tt < 1 - 1e-9 && uu > 1e-9 && uu < 1 - 1e-9)
                        cuts.Add((tt, a + (b - a) * tt));
                }
                cuts.Sort((x, y) => x.t.CompareTo(y.t));
                int prev = Node(cuts[0].p);
                for (int k = 1; k < cuts.Count; k++)
                {
                    int cur = Node(cuts[k].p);
                    if (cur == prev) continue;
                    var key = prev < cur ? (prev, cur) : (cur, prev);
                    if (!Edges.ContainsKey(key) || segs[i].Role == Role.Beam) Edges[key] = segs[i].Role;
                    prev = cur;
                }
            }
        }

        public void PruneDangling(Model m)
        {
            var adj = new Dictionary<int, HashSet<int>>();
            foreach (var e in Edges.Keys)
            {
                if (!adj.ContainsKey(e.Item1)) adj[e.Item1] = new HashSet<int>();
                if (!adj.ContainsKey(e.Item2)) adj[e.Item2] = new HashSet<int>();
                adj[e.Item1].Add(e.Item2); adj[e.Item2].Add(e.Item1);
            }
            var originalEnds = adj.Where(kv => kv.Value.Count == 1).Select(kv => kv.Key).ToList();
            bool changed = true; int removed = 0;
            while (changed)
            {
                changed = false;
                foreach (var v in adj.Keys.ToList())
                {
                    if (!adj.ContainsKey(v) || adj[v].Count != 1) continue;
                    int w = adj[v].First();
                    adj[w].Remove(v); adj.Remove(v);
                    Edges.Remove(v < w ? (v, w) : (w, v));
                    removed++; changed = true;
                }
            }
            foreach (var v in originalEnds)
            {
                V2 p = Nodes[v];
                m.DanglingEnds.Add(p);
                double best = double.MaxValue; V2 bp = p;
                foreach (var o in originalEnds) if (o != v && Nodes[o].Dist(p) < best) { best = Nodes[o].Dist(p); bp = Nodes[o]; }
                m.Diag.Add(best < double.MaxValue
                    ? $"GAP: free line end at {p}; nearest other free end {bp} is {best:0.###} away. Not closed automatically."
                    : $"GAP: free line end at {p}. Not closed automatically.");
            }
            if (removed > 0) m.Diag.Add($"Pruned {removed} dangling edge(s) that cannot bound a panel.");
        }

        public List<(List<V2> loop, int comp)> TraceFaces()
        {
            var parent = new Dictionary<int, int>();
            int Find(int x) { if (!parent.ContainsKey(x)) parent[x] = x; while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
            foreach (var e in Edges.Keys) parent[Find(e.Item1)] = Find(e.Item2);
            var outg = new Dictionary<int, List<int>>();
            foreach (var e in Edges.Keys)
            {
                if (!outg.ContainsKey(e.Item1)) outg[e.Item1] = new List<int>();
                if (!outg.ContainsKey(e.Item2)) outg[e.Item2] = new List<int>();
                outg[e.Item1].Add(e.Item2); outg[e.Item2].Add(e.Item1);
            }
            foreach (var kv in outg)
            {
                V2 o = Nodes[kv.Key];
                kv.Value.Sort((x, y) => Math.Atan2(Nodes[x].Y - o.Y, Nodes[x].X - o.X)
                                .CompareTo(Math.Atan2(Nodes[y].Y - o.Y, Nodes[y].X - o.X)));
            }
            var used = new HashSet<(int, int)>();
            var faces = new List<(List<V2>, int)>();
            foreach (var e in Edges.Keys)
                foreach (var start in new[] { (e.Item1, e.Item2), (e.Item2, e.Item1) })
                {
                    if (used.Contains(start)) continue;
                    var loop = new List<V2>();
                    var cur = start;
                    int guard = 0;
                    while (!used.Contains(cur) && guard++ < 100000)
                    {
                        used.Add(cur); loop.Add(Nodes[cur.Item1]);
                        var list = outg[cur.Item2];
                        int idx = list.IndexOf(cur.Item1);
                        cur = (cur.Item2, list[(idx - 1 + list.Count) % list.Count]);
                    }
                    if (loop.Count >= 3) faces.Add((loop, Find(start.Item1)));
                }
            return faces;
        }

        // Fraction of a polygon's boundary length lying on graph edges of a role.
        public double RoleFraction(IList<V2> poly, Role role)
        {
            double total = 0, hit = 0;
            for (int i = 0; i < poly.Count; i++)
            {
                V2 a = poly[i], b = poly[(i + 1) % poly.Count];
                double l = a.Dist(b); total += l;
                V2 mid = (a + b) * 0.5;
                foreach (var e in Edges)
                    if (e.Value == role && G.SegDist(mid, Nodes[e.Key.Item1], Nodes[e.Key.Item2], out _) <= snap) { hit += l; break; }
            }
            return total > 0 ? hit / total : 0;
        }
    }

    // ------------------------------------------------------------------ self tests (pure geometry)

    public static class SelfTest
    {
        public static List<string> RunAll()
        {
            var log = new List<string>();
            int pass = 0, fail = 0;
            void Check(string name, bool ok, string detail = "")
            {
                if (ok) pass++; else fail++;
                log.Add((ok ? "PASS " : "FAIL ") + name + (detail.Length > 0 ? " - " + detail : ""));
            }
            var s = new CrankSettings();
            SpanResult X(Panel p) => p.Spans[0];

            // REGRESSION (field report 2026-11-01): bounded faces were left at the enum default (Outer) and skipped.
            var m0 = Pipeline.Run(Rect(120, 96, 8), s);
            Check("faces: exactly one outer face per connected drawing", m0.Faces.Count(f => f.Cls == FaceClass.Outer) == 1,
                  $"{m0.Faces.Count(f => f.Cls == FaceClass.Outer)} outer of {m0.Faces.Count}");
            Check("faces: no face left unclassified", m0.Faces.All(f => f.Cls != FaceClass.Unclassified));
            Check("faces: the panel is found as a slab", m0.Panels.Count(p => p.Face.Cls == FaceClass.Slab) == 1);
            SpanResult Y(Panel p) => p.Spans[1];

            // Two bays 120 x 96 clear, 8 in beams, fragmented faces with 0.004 in endpoint noise.
            var m1 = Pipeline.Run(TwoBay(0, 8, 8, true, false, false), s);
            var slabs = m1.Panels.Where(p => p.Face.Cls == FaceClass.Slab).OrderBy(p => p.Face.Centroid.X).ToList();
            Check("fragmented faces: two panels found", slabs.Count == 2, $"found {slabs.Count}");
            if (slabs.Count == 2)
            {
                var b1 = slabs[0];
                Check("clear spans 120 x 96", Near(X(b1).L, 120, 0.02) && Near(Y(b1).L, 96, 0.02), $"{X(b1).L:0.###} x {Y(b1).L:0.###}");
                Check("supports are 8 in beams", b1.Spans.All(x => x.Support1 == "BEAM" && Near(x.W1, 8, 0.02) && x.Support2 == "BEAM" && Near(x.W2, 8, 0.02)));
                var x0 = X(b1);
                Check("120 in span is cranked", x0.Type == SpanType.Crank && x0.Bars.Count(b => b.Kind == "CRANK") == 2);
                if (x0.Bars.Count >= 2)
                {
                    var A = x0.Bars[0].Pts; var B = x0.Bars[1].Pts;
                    Check("bar A jog middle at L/4 from its support face", Near(((A[1] + A[2]) * 0.5 - x0.P1).Dot(x0.D), x0.L / 4, 1e-6));
                    Check("bar B jog middle at L/4 from the opposite face", Near((x0.P2 - (B[1] + B[2]) * 0.5).Dot(x0.D), x0.L / 4, 1e-6));
                    Check("bars start at the support outer faces", Near((x0.P1 - A[0]).Dot(x0.D), 8, 1e-6) && Near((B[0] - x0.P2).Dot(x0.D), 8, 1e-6));
                    Check("cranked parts 6 in apart, starts 0.54 in apart",
                          Near((B[3] - A[3]).Dot(x0.V), 6.0, 1e-6) && Near(Math.Abs((B[0] - A[0]).Dot(x0.V)), 0.54, 1e-6));
                }
                Check("extra bar only at the exterior end of bay 1 X", x0.Beyond1 == "EXT" && x0.Beyond2 == "CONT" &&
                      x0.Bars.Count(b => b.Kind == "EXTRA") == 1, $"{x0.Beyond1}/{x0.Beyond2}");
                Check("extra bar runs from outer face to the L/4 jog", x0.Bars.Where(b => b.Kind == "EXTRA").All(b =>
                      Near((b.Pts[1] - x0.P1).Dot(x0.D), x0.L / 4, 1e-6)));
            }

            // Mixed widths: middle beam 6 in, perimeter 10 in.
            var m2 = Pipeline.Run(TwoBay(0, 10, 6, false, false, false), s);
            var p2 = m2.Panels.Where(p => p.Face.Cls == FaceClass.Slab).OrderBy(p => p.Face.Centroid.X).ToList();
            Check("mixed widths: two panels", p2.Count == 2);
            if (p2.Count == 2)
                Check("mixed widths: X supports 10 and 6", Near(X(p2[0]).W1, 10, 0.02) && Near(X(p2[0]).W2, 6, 0.02),
                      $"{X(p2[0]).W1:0.##}/{X(p2[0]).W2:0.##}");

            // Drafting frame (unconnected) and crossed opening in bay 2.
            var m3 = Pipeline.Run(TwoBay(0, 8, 8, false, true, true), s);
            Check("frame rejected by connectivity", m3.RejectedSegs.Count >= 4, $"{m3.RejectedSegs.Count} rejected");
            Check("crossed bay becomes opening", m3.Panels.Count(p => p.Face.Cls == FaceClass.Opening) == 1 &&
                                                  m3.Panels.Count(p => p.Face.Cls == FaceClass.Slab) == 1);

            // Rotated 30 degrees: same spans.
            var m4 = Pipeline.Run(TwoBay(30, 8, 8, true, false, false), s);
            var p4 = m4.Panels.Where(p => p.Face.Cls == FaceClass.Slab).ToList();
            Check("rotated: two panels", p4.Count == 2);
            if (p4.Count == 2)
            {
                var ls = p4[0].Spans.Select(x => x.L).OrderBy(x => x).ToList();
                Check("rotated: spans 96 and 120", Near(ls[0], 96, 0.05) && Near(ls[1], 120, 0.05), $"{ls[0]:0.###}/{ls[1]:0.###}");
                Check("rotated: both directions cranked", p4[0].Spans.All(x => x.Type == SpanType.Crank && x.Eligible));
            }

            // Missing panel face line: bay 1 merges with the beam strips; it must be reported, not cranked.
            var input5 = TwoBay(0, 8, 8, false, false, false);
            input5.Segs.RemoveAll(sg => sg.Src == "bay1_e3");
            var m5 = Pipeline.Run(input5, s);
            Check("missing face line: only bay 2 is a slab", m5.Panels.Count(p => p.Face.Cls == FaceClass.Slab) == 1,
                  $"{m5.Panels.Count(p => p.Face.Cls == FaceClass.Slab)} slab panels");
            Check("missing face line: region reported unresolved", m5.Faces.Any(f => f.Cls == FaceClass.Unresolved));

            // 8 in rule, per direction: a 60 x 7.5 in panel skips Y (< 8 in); X is not skipped for span length.
            var s6 = new CrankSettings { MaxBeamWidthIn = 6, MinBeamWidthIn = 2 };
            var m6 = Pipeline.Run(Rect(60, 7.5, 3), s6);
            var p6 = m6.Panels.Where(p => p.Face.Cls == FaceClass.Slab).OrderByDescending(p => p.Face.Area).FirstOrDefault();
            Check("7.5 in span skipped (< 8 in)", p6 != null && Y(p6).Type == SpanType.Skip && Y(p6).Reason.Contains("< 8"),
                  p6 == null ? "no panel" : Y(p6).Reason);
            Check("60 in direction not skipped for length", p6 != null && !X(p6).Reason.Contains("< 8"), p6 == null ? "no panel" : X(p6).Reason);
            Check("no separate crank threshold: 60 in span is cranked when bars fit",
                  Pipeline.Run(Rect(60, 50, 8), s).Panels.Where(p => p.Face.Cls == FaceClass.Slab).All(p => p.Spans.All(x => x.Type == SpanType.Skip && x.Reason.StartsWith("unconfirmed"))) &&
                  Pipeline.Run(Confirmed(Rect(60, 50, 8), new V2(30, 25)), s).Panels.Where(p => p.Face.Cls == FaceClass.Slab).All(p => p.Spans.All(x => x.Type == SpanType.Crank && x.Eligible)));

            // Edge strip: 24 in strip between the top beam and the free slab edge.
            var m7 = Pipeline.Run(EdgeStrip(), s);
            var main = m7.Panels.Where(p => p.Face.Cls == FaceClass.Slab).OrderBy(p => p.Face.Centroid.Y).ToList();
            Check("edge strip: main panel and strip found", main.Count == 2, $"{main.Count} panels");
            if (main.Count == 2)
            {
                var y = Y(main[0]);
                double top = y.Bars.Count > 0 ? y.Bars.SelectMany(b => b.Pts).Max(q => q.Y) : 0;
                Check("edge strip: cranked bars continue to the slab edge", y.Beyond2 == "EDGE" && Near(top, 152, 0.01), $"{y.Beyond2}, top {top:0.##}");
                Check("edge strip: strip's own Y bars skipped", Y(main[1]).Type == SpanType.Skip && Y(main[1]).Reason.StartsWith("covered"), Y(main[1]).Reason);
            }

            // Island: panel drawn as a separate rectangle inside a beam ring (no connecting lines).
            var im8 = new InputModel();
            AddBox(im8, 0, 0, 120, 120, "inner");
            AddBox(im8, -8, -8, 128, 128, "outer");
            var m8 = Pipeline.Run(im8, s);
            var p8 = m8.Panels.Where(p => p.Face.Cls == FaceClass.Slab).ToList();
            Check("island: ring is a beam strip, not a slab", p8.Count == 1 && Near(p8[0].Face.Area, 14400, 0.5), $"{p8.Count} slab(s)");
            if (p8.Count == 1) Check("island: panel cranked with 8 in supports", p8[0].Spans.All(x => x.Type == SpanType.Crank && x.Eligible && Near(x.W1, 8, 0.02)));

            // Centerline beams (grid at x = 0, 128, 256; y = 0, 104) with an 8 in width setting.
            var im9 = new InputModel();
            foreach (var (a9, b9) in new[] { (new V2(0, 0), new V2(256, 0)), (new V2(0, 104), new V2(256, 104)),
                                             (new V2(0, 0), new V2(0, 104)), (new V2(128, 0), new V2(128, 104)), (new V2(256, 0), new V2(256, 104)) })
                im9.Segs.Add(new InSeg(a9, b9, Role.Beam, "cl"));
            var m9a = Pipeline.Run(im9, s);
            Check("centerlines without a width: stops with a message", m9a.Fatal != null && m9a.Fatal.Contains("CenterlineBeamWidthIn"));
            var m9 = Pipeline.Run(im9, new CrankSettings { CenterlineBeamWidthIn = 8 });
            var p9 = m9.Panels.Where(p => p.Face.Cls == FaceClass.Slab).ToList();
            Check("centerlines with 8 in width: two 120 x 96 panels", p9.Count == 2 && p9.All(p => Near(X(p).L, 120, 0.05) && Near(Y(p).L, 96, 0.05)),
                  string.Join("; ", p9.Select(p => $"{X(p).L:0.##}x{Y(p).L:0.##}")));

            // Wall-only structure: two bays bounded by 8 in wall faces (no beams, no columns).
            var im10 = TwoBay(0, 8, 8, false, false, false);
            foreach (var sg in im10.Segs) sg.Role = Role.Wall;
            im10.Columns.Clear();
            var m10 = Pipeline.Run(im10, s);
            var p10 = m10.Panels.Where(p => p.Face.Cls == FaceClass.Slab).ToList();
            // Double-line drafting border (6 in apart) around a beam structure must not be kept.
            var im12 = TwoBay(0, 8, 8, false, false, false);
            foreach (double off in new[] { 300.0, 306.0 })
            {
                V2 a = new V2(-off, -off), b = new V2(248 + off, -off), c = new V2(248 + off, 104 + off), d = new V2(-off, 104 + off);
                im12.Segs.Add(new InSeg(a, b, Role.Wall, "border")); im12.Segs.Add(new InSeg(b, c, Role.Wall, "border"));
                im12.Segs.Add(new InSeg(c, d, Role.Wall, "border")); im12.Segs.Add(new InSeg(d, a, Role.Wall, "border"));
            }
            var m12 = Pipeline.Run(im12, s);
            Check("double-line border rejected as a frame", m12.Panels.Count(p => p.Face.Cls == FaceClass.Slab) == 2 && m12.RejectedSegs.Count == 8,
                  $"{m12.Panels.Count(p => p.Face.Cls == FaceClass.Slab)} slabs, {m12.RejectedSegs.Count} rejected");

            Check("wall-only structure kept; walls support the panels", p10.Count == 2 && p10.All(p => p.Spans.All(x => x.Support1 == "WALL" && x.Eligible)),
                  $"{p10.Count} panels");

            // Opening drawn as a closed outline on an opening layer (no crosses, no label).
            var im11 = TwoBay(0, 8, 8, false, false, false);
            im11.OpeningPoints.Add(new V2(128 + 60, 48));
            var m11 = Pipeline.Run(im11, s);
            Check("opening-layer outline excludes the bay", m11.Panels.Count(p => p.Face.Cls == FaceClass.Opening) == 1);

            // REGRESSION (finding 3): no clear bar position -> explicit skip, no bars.
            var im13 = new InputModel();
            AddBox(im13, 0, 0, 120, 40, "panel");
            AddBox(im13, -8, -8, 128, 48, "ring");
            im13.Columns.Add(new List<V2> { new V2(128, -8), new V2(140, -8), new V2(140, 48), new V2(128, 48) });
            var p13 = Pipeline.Run(im13, s).Panels.Where(p => p.Face.Cls == FaceClass.Slab).ToList();
            Check("failed positioning: span skipped with reason, no bars", p13.Count == 1 && X(p13[0]).Type == SpanType.Skip &&
                  X(p13[0]).Bars.Count == 0 && X(p13[0]).Reason.StartsWith("no clear bar position"), p13.Count == 1 ? X(p13[0]).Reason : $"{p13.Count} panels");
            if (p13.Count == 1) Check("failed positioning: other direction unaffected", Y(p13[0]).Type == SpanType.Crank && Y(p13[0]).Eligible, Y(p13[0]).Reason);

            // REGRESSION (finding 4): bars must not cross a notch between check points.
            var im14 = new InputModel();
            AddBox(im14, 0, 0, 120, 60, "panel");
            AddBox(im14, -8, -8, 128, 68, "ring");
            im14.Columns.Add(new List<V2> { new V2(55, 31), new V2(65, 31), new V2(65, 68), new V2(55, 68) });
            var m14 = Pipeline.Run(im14, s);
            var p14 = m14.Panels.Where(p => p.Face.Cls == FaceClass.Slab).ToList();
            bool InNotch(V2 q) => q.X > 55.01 && q.X < 64.99 && q.Y > 31.01 && q.Y < 59.99;
            Check("notch: no bar passes through the notch", p14.Count == 1 && !p14[0].Spans.SelectMany(x => x.Bars).Any(bb => Crosses(bb, InNotch)));
            if (p14.Count == 1) Check("notch: X span that would cross it is skipped with reason", X(p14[0]).Bars.Count == 0 && X(p14[0]).Reason.Contains("leaves the panel"), X(p14[0]).Reason);

            // REGRESSION (finding 4): bars must not cross a hole (unconnected island inside the panel).
            var im15 = new InputModel();
            AddBox(im15, 0, 0, 120, 60, "panel");
            AddBox(im15, -8, -8, 128, 68, "ring");
            im15.Columns.Add(new List<V2> { new V2(55, 25), new V2(65, 25), new V2(65, 35), new V2(55, 35) });
            var p15 = Pipeline.Run(im15, s).Panels.Where(p => p.Face.Cls == FaceClass.Slab).ToList();
            bool InHole(V2 q) => q.X > 55.01 && q.X < 64.99 && q.Y > 25.01 && q.Y < 34.99;
            Check("hole: panel found with the island subtracted", p15.Count == 1 && p15[0].Face.Holes.Count == 1, $"{p15.Count} panels");
            if (p15.Count == 1) Check("hole: no bar passes through the hole", !p15[0].Spans.SelectMany(x => x.Bars).Any(bb => Crosses(bb, InHole)));

            // REGRESSION (finding 5): zero qualifying spans still removes the previous output; re-runs do not accumulate.
            var sink = new FakeSink();
            for (int i = 0; i < 5; i++) sink.Items.Add("CRANK");
            sink.Items.Add("USER"); sink.Items.Add("USER");
            var im16 = TwoBay(0, 8, 8, false, false, false);
            im16.VoidPoints.Add(new V2(60, 48)); im16.VoidPoints.Add(new V2(188, 48));
            var res16 = Generator.Apply(Pipeline.Run(im16, s), sink);
            Check("stale output: zero spans removes previous bars", res16.Removed == 5 && res16.Added == 0 && sink.Items.Count(x => x == "CRANK") == 0);
            Check("stale output: unrelated entities untouched", sink.Items.Count(x => x == "USER") == 2);
            var m17 = Pipeline.Run(TwoBay(0, 8, 8, false, false, false), s);
            Generator.Apply(m17, sink); var r17 = Generator.Apply(m17, sink);
            Check("re-run replaces output (no duplicates)", sink.Items.Count(x => x == "CRANK") == r17.Added && r17.Added > 0, $"{sink.Items.Count(x => x == "CRANK")} vs {r17.Added}");

            // REGRESSION (finding 6): undefined INSUNITS is never assumed from display settings.
            Check("units: INSUNITS undefined + LUNITS 4 needs confirmation", UnitRules.Resolve(0, 4, null, null, out _, out _) == UnitStatus.NeedsConfirmation);
            Check("units: INSUNITS undefined + LUNITS 2 needs confirmation", UnitRules.Resolve(0, 2, null, null, out _, out _) == UnitStatus.NeedsConfirmation);
            Check("units: confirmed scale is used", UnitRules.Resolve(0, 4, null, 25.4, out double c1, out _) == UnitStatus.Resolved && Near(c1, 25.4, 1e-12));
            Check("units: INSUNITS millimeters", UnitRules.Resolve(4, 2, null, null, out double c2, out _) == UnitStatus.Resolved && Near(c2, 25.4, 1e-12));
            Check("units: settings override wins", UnitRules.Resolve(4, 2, 1.0, null, out double c3, out _) == UnitStatus.Resolved && Near(c3, 1.0, 1e-12));

            // REGRESSION (finding 7): an unconfirmed small cell gets no bars; Slab confirms, Void excludes.
            var p18 = Pipeline.Run(Rect(60, 50, 8), s).Panels.Where(p => p.Face.Cls == FaceClass.Slab).ToList();
            Check("review: unconfirmed small cell gets no bars", p18.Count == 1 && p18[0].NeedsReview && p18[0].Spans.All(x => x.Bars.Count == 0 && x.Reason.StartsWith("unconfirmed")));
            var p19 = Pipeline.Run(Confirmed(Rect(60, 50, 8), new V2(30, 25)), s).Panels.Where(p => p.Face.Cls == FaceClass.Slab).ToList();
            Check("review: confirmed as Slab gets bars", p19.Count == 1 && p19[0].Confirmed && p19[0].Spans.All(x => x.Eligible));
            var im20 = Rect(60, 50, 8); im20.VoidPoints.Add(new V2(30, 25));
            var m20 = Pipeline.Run(im20, s);
            Check("review: marked Void becomes an opening", m20.Panels.Count(p => p.Face.Cls == FaceClass.Opening) == 1 && m20.Panels.Count(p => p.Face.Cls == FaceClass.Slab) == 0);

            // SAMPLE 2 field report: column blocks on layer 0, concealed beams, own layers.
            Check("roles: column block on layer 0 is a column", LayerRoles.Resolve("0", "Muz Mys col", s) == Role.Column);
            Check("roles: CNB (concealed beam) layer is a beam", LayerRoles.Resolve("CNB", null, s) == Role.Beam);
            Check("roles: plugin's own layers have no role", LayerRoles.Resolve(s.InspectLayer, "COLUMN", s) == null && LayerRoles.Resolve(s.CrankLayer, null, s) == null);
            Check("roles: unrelated block on layer 0 has no role", LayerRoles.Resolve("0", "TITLEBLOCK", s) == null);

            // SAMPLE 2 field report: opening crosses drawn on the BEAM layer.
            var im21 = TwoBay(0, 8, 8, false, false, false);
            im21.Segs.Add(new InSeg(new V2(128, 0), new V2(248, 96), Role.Beam, "x1"));
            im21.Segs.Add(new InSeg(new V2(128, 96), new V2(248, 0), Role.Beam, "x2"));
            var m21 = Pipeline.Run(im21, s);
            Check("beam-layer cross marks an opening", m21.Panels.Count(p => p.Face.Cls == FaceClass.Opening) == 1 && m21.Panels.Count(p => p.Face.Cls == FaceClass.Slab) == 1);
            Check("rotated plan: beam faces never become markers", Pipeline.Run(TwoBay(30, 8, 8, true, false, false), s).Markers.Count == 0);

            // SAMPLE 2 convention: jog starts at L/4, continuity between long spans, extras where no continuity.
            var s22 = new CrankSettings { BendAnchor = "Start", ContinuityAtSupports = true, ContinuityMinSpanIn = 108, ExtraBarsAt = "EndsWithoutContinuity" };
            var p22 = Pipeline.Run(TwoBay(0, 8, 8, false, false, false), s22).Panels.Where(p => p.Face.Cls == FaceClass.Slab).OrderBy(p => p.Face.Centroid.X).ToList();
            if (p22.Count == 2)
            {
                var x22 = X(p22[0]); var A22 = x22.Bars[0].Pts; var B22 = x22.Bars[1].Pts;
                Check("convention: jog starts at L/4", Near((A22[1] - x22.P1).Dot(x22.D), x22.L / 4, 1e-6));
                Check("convention: bar from the shared support starts at the neighbour's L/4", Near(B22[0].X, 128 + 120 / 4.0, 1e-6), $"{B22[0].X:0.###}");
                Check("convention: bar A still ends at the far outer face", Near(A22[3].X, 128, 1e-6), $"{A22[3].X:0.###}");
                Check("convention: extra only at the end without continuity", x22.Bars.Count(b => b.Kind == "EXTRA") == 1 && x22.Bars.Where(b => b.Kind == "EXTRA").All(b => b.Pts[0].X < 0));
                Check("convention: extra ends at the L/4 point", x22.Bars.Where(b => b.Kind == "EXTRA").All(b => Near((b.Pts[1] - x22.P1).Dot(x22.D), x22.L / 4, 1e-6)));
                Check("convention: short spans (96 in < 108) get no continuity, extras at both ends", Y(p22[0]).Bars.Count(b => b.Kind == "EXTRA") == 2);
            }
            else Check("convention: two panels", false, $"{p22.Count}");
            Check("default convention unchanged (no continuity)", slabs.Count == 2 && X(slabs[0]).Bars.Count == 3);

            // Scope cutting the structure is reported.
            var im23 = TwoBay(0, 8, 8, false, false, false);
            im23.Segs.RemoveAll(sg => sg.Src == "outerRight");
            im23.ScopeMin = new V2(-50, -50); im23.ScopeMax = new V2(256, 150);
            Check("scope boundary cutting the plan is reported", Pipeline.Run(im23, s).Diag.Any(x => x.StartsWith("SCOPE")));

            // Narrow panel between two beams (Sample 2 top band: 6 in beam, 12 in slab, 8 in beam).
            var m24 = Pipeline.Run(Bands(100, 108, 120, 126), s);
            Face At24(double y) => m24.Faces.FirstOrDefault(f => f.Cls != FaceClass.Outer && f.Contains(new V2(60, y)));
            Check("strip between beams: 12 in band is a slab", At24(114)?.Cls == FaceClass.Slab, At24(114)?.Cls.ToString());
            Check("strip between beams: the 8 in and 6 in beams stay strips", At24(104)?.Cls == FaceClass.Strip && At24(123)?.Cls == FaceClass.Strip);
            var p24 = m24.Panels.FirstOrDefault(p => p.Face == At24(114));
            Check("strip between beams: bars along the band", p24 != null && X(p24).Eligible, p24 == null ? "no panel" : X(p24).Reason);
            var m25 = Pipeline.Run(Bands(100, 108, 116, 124), s);
            Check("equal strips: middle stays a strip and is reported", m25.Faces.First(f => f.Cls != FaceClass.Outer && f.Contains(new V2(60, 112))).Cls == FaceClass.Strip &&
                  m25.Diag.Any(x => x.StartsWith("UNRESOLVED: strip")));
            Check("strip between beams can be switched off", Pipeline.Run(Bands(100, 108, 120, 126), new CrankSettings { NarrowPanelBetweenBeams = false })
                  .Faces.First(f => f.Cls != FaceClass.Outer && f.Contains(new V2(60, 114))).Cls == FaceClass.Strip);

            // Diagonal beams with parallel faces cross near their middles: supports, not an opening marker.
            var im26 = TwoBay(0, 8, 8, false, false, false);
            foreach (double o in new[] { 0.0, 8.0 })
            {
                im26.Segs.Add(new InSeg(new V2(128 + o, 0), new V2(248, 96 - o), Role.Beam, "diagA"));
                im26.Segs.Add(new InSeg(new V2(128 + o, 96), new V2(248, o), Role.Beam, "diagB"));
            }
            var m26 = Pipeline.Run(im26, s);
            Check("crossing diagonal beams are not an opening marker", m26.Markers.Count == 0 && m26.Diag.Any(x => x.StartsWith("UNRESOLVED: crossing")), $"{m26.Markers.Count} markers");

            // Edge strip exactly at the depth limit counts as an edge strip.
            var p27 = Pipeline.Run(EdgeStrip(36), s).Panels.Where(p => p.Face.Cls == FaceClass.Slab).OrderBy(p => p.Face.Centroid.Y).ToList();
            Check("edge strip at exactly the depth limit", p27.Count == 2 && Y(p27[0]).Beyond2 == "EDGE", p27.Count == 2 ? Y(p27[0]).Beyond2 : $"{p27.Count} panels");

            // Continuation rejected: a void blocks the way through the strip, so the claimant ends at its own support.
            var im28 = EdgeStrip(24);
            AddBox(im28, 50, 134, 70, 146, "void");
            im28.VoidPoints.Add(new V2(60, 140));
            var p28 = Pipeline.Run(im28, s).Panels.Where(p => p.Face.Cls == FaceClass.Slab).OrderBy(p => p.Face.Centroid.Y).ToList();
            if (p28.Count == 2)
            {
                var y28 = Y(p28[0]);
                Check("rolled back continuation: claimant keeps bars, ending at its support", y28.Eligible && y28.Bars.SelectMany(b => b.Pts).Max(q => q.Y) <= 128.01 && y28.Reason.Contains("rolled back"), y28.Reason);
                Check("rolled back continuation: neighbour is not left as covered", !Y(p28[1]).Reason.StartsWith("covered"), Y(p28[1]).Reason);
            }
            else Check("rolled back continuation: two panels", false, $"{p28.Count}");

            // The other anchors stay available as explicit conventions.
            var s38 = new CrankSettings { BendAnchor = "End" };
            var p38 = Pipeline.Run(TwoBay(0, 8, 8, false, false, false), s38).Panels.Where(p => p.Face.Cls == FaceClass.Slab).OrderBy(p => p.Face.Centroid.X).First();
            Check("convention: BendAnchor End puts the jog end at L/4", Near((X(p38).Bars[0].Pts[2] - X(p38).P1).Dot(X(p38).D), X(p38).L / 4, 1e-6));

            // Sample 2 drafting style: parallel jogs, drafted stations, second bar hidden, straight bars in small panels.
            var s39 = new CrankSettings { JogPattern = "Parallel", BendAnchor = "Start", SecondBarLinetype = "HIDDEN", BendStationTable = new[] { new double[] { 31, 30 } } };
            var x39 = X(Pipeline.Run(TwoBay(0, 8, 8, false, false, false), s39).Panels.Where(p => p.Face.Cls == FaceClass.Slab).OrderBy(p => p.Face.Centroid.X).First());
            Check("style: parallel jogs move the same way, 6 in apart", Near(x39.Bars[0].Pts[0].Y - x39.Bars[0].Pts[3].Y, 3.27, 1e-6) && Near(x39.Bars[1].Pts[0].Y - x39.Bars[1].Pts[3].Y, 3.27, 1e-6) &&
                  Near(x39.Bars[0].Pts[3].Y - x39.Bars[1].Pts[3].Y, 6, 1e-6));
            Check("style: drafted station replaces exact L/4", Near((x39.Bars[0].Pts[1] - x39.P1).Dot(x39.D), 30, 1e-6), $"{(x39.Bars[0].Pts[1] - x39.P1).Dot(x39.D):0.###}");
            var parts39 = x39.Bars[0].Parts();
            Check("style: a crank is dashed from its start to the jog end, then by layer", parts39.Count == 2 && parts39[0].Linetype == "HIDDEN" && parts39[0].Pts.Count == 3 && parts39[1].Linetype == "" && parts39[1].Pts.Count == 2 &&
                  parts39[0].Pts[2].Dist(parts39[1].Pts[0]) < 1e-9 && parts39[1].Pts[1].Dist(x39.Bars[0].Pts[3]) < 1e-9);
            Check("style: both cranks and the extras take the line type", x39.Bars.All(b => b.Linetype == "HIDDEN") && x39.Bars.Any(b => b.Kind == "EXTRA"));
            Check("style: without a line type a crank stays one piece", X(Pipeline.Run(TwoBay(0, 8, 8, false, false, false), s).Panels.First(p => p.Face.Cls == FaceClass.Slab)).Bars[0].Parts().Count == 1);
            var s40 = new CrankSettings { StraightBarsMaxLongSideIn = 60, StraightBarsMaxShortSideIn = 50 };
            var c40 = Pipeline.Run(Confirmed(Rect(60, 50, 8), new V2(30, 25)), s40).Panels.First(p => p.Face.Cls == FaceClass.Slab);
            Check("style: small panel gets two straight bars", c40.Spans.All(x => x.Bars.Count == 2 && x.Bars.All(b => b.Kind == "STRAIGHT" && b.Pts.Count == 2)));
            var sTxt = new CrankSettings { AddAnnotations = true, SpanLabels = new[] { new LabelRule { MinIn = 90, MaxIn = 130, Text = "8%%C @ 6\"c/c" } } };
            var dTxt = Pipeline.Run(TwoBay(0, 8, 8, false, false, false), sTxt).Annots.Where(x => x.Tag.StartsWith("P0") && x.Tag.Contains("distribution")).Take(2).ToList();
            Check("annotations: the labels of the two directions do not sit at the same point", dTxt.Count == 2 && dTxt.All(x => x.HasTextAt) && dTxt[0].TextAt.Dist(dTxt[1].TextAt) > 12, dTxt.Count == 2 ? $"{dTxt[0].TextAt.Dist(dTxt[1].TextAt):0.#} apart" : $"{dTxt.Count} labels");

            var s41 = new CrankSettings { StraightBarsMaxLongSideIn = 60, StraightBarsMaxShortSideIn = 50 };
            var c41 = Pipeline.Run(Confirmed(Rect(60 + 1e-6, 50 + 1e-6, 8), new V2(30, 25)), s41).Panels.First(p => p.Face.Cls == FaceClass.Slab);
            Check("style: a panel a hair over the size limit still gets straight bars", c41.Spans.All(x => x.Bars.Count == 2 && x.Bars.All(b => b.Kind == "STRAIGHT")));
            var c42 = Pipeline.Run(Confirmed(Rect(62, 50, 8), new V2(30, 25)), s41).Panels.First(p => p.Face.Cls == FaceClass.Slab);
            Check("style: a panel clearly over the size limit is cranked", c42.Spans.Any(x => x.Bars.Any(b => b.Kind == "CRANK")));

            // A column on the bar line beyond the support: moved off it by default, kept on it when allowed.
            InputModel ColumnOnLine()
            {
                var im = new InputModel();
                AddBox(im, 0, 0, 120, 40, "panel");
                AddBox(im, -8, -8, 128, 48, "ring");
                im.Columns.Add(new List<V2> { new V2(128, -8), new V2(140, -8), new V2(140, 48), new V2(128, 48) });
                return im;
            }
            var pC1 = Pipeline.Run(ColumnOnLine(), new CrankSettings { BarsMayRunThroughColumns = true }).Panels.First(p => p.Face.Cls == FaceClass.Slab);
            Check("column on the bar line: bars stay on the centre line when allowed", X(pC1).Eligible && Near(X(pC1).Shift, 0, 1e-9) && X(pC1).Clear, X(pC1).Reason);
            var pC2 = Pipeline.Run(ColumnOnLine(), s).Panels.First(p => p.Face.Cls == FaceClass.Slab);
            Check("column on the bar line: unchanged when not allowed", !X(pC2).Eligible && X(pC2).Reason.StartsWith("no clear bar position"), X(pC2).Reason);

            // Annotations: off by default; bar sizes come only from rules; station dimensions measure to the jog start.
            var mA0 = Pipeline.Run(TwoBay(0, 8, 8, false, false, false), s);
            Check("annotations: none unless switched on", mA0.Annots.Count == 0);
            var sA1 = new CrankSettings { AddAnnotations = true, BendAnchor = "Start" };
            var mA1 = Pipeline.Run(TwoBay(0, 8, 8, false, false, false), sA1);
            Check("annotations: no rule means no invented bar size, and it is reported", !mA1.Annots.Any(x => x.Text.Contains("@")) && mA1.Diag.Any(x => x.StartsWith("LABELS")));
            var st1 = mA1.Annots.First(x => x.Tag.EndsWith("X-station1"));
            Check("annotations: station dimension runs from the face to the jog start", Near(st1.A.Dist(st1.B), 30, 1e-6), $"{st1.A.Dist(st1.B):0.###}");
            var sA2 = new CrankSettings { AddAnnotations = true, SpanLabels = new[] { new LabelRule { MinIn = 100, MaxIn = 130, Text = "8%%C @ 6\"c/c" } } };
            var mA2 = Pipeline.Run(TwoBay(0, 8, 8, false, false, false), sA2);
            Check("annotations: a span rule labels the distribution dimension", mA2.Annots.Count(x => x.Tag.EndsWith("X-distribution") && x.Text.Contains("8%%C @ 6")) == 2);
            var sinkA = new FakeSink();
            Generator.Apply(mA2, sinkA); int nA = sinkA.Items.Count; Generator.Apply(mA2, sinkA);
            Check("annotations: re-run replaces them (no duplicates)", sinkA.Items.Count == nA);

            // Concealed beams: clear span over 15 ft gets one at its centre.
            var sCb = new CrankSettings { ConcealedBeamSpanIn = 180 };
            var mCb1 = Pipeline.Run(Rect(300, 100, 8), sCb);
            var pCb1 = mCb1.Panels.Where(p => p.Face.Cls == FaceClass.Slab).OrderBy(p => p.Face.Centroid.X).ToList();
            Check("concealed beam: 300 in span divides into two panels with an 8 in beam at its centre", pCb1.Count == 2 && Near(X(pCb1[0]).L, 146, 0.05) && Near(X(pCb1[1]).L, 146, 0.05),
                  string.Join("/", pCb1.Select(p => $"{X(p).L:0.##}")));
            Check("concealed beam: outline and C.B label are output", mCb1.Annots.Count(x => x.Kind == "CB") == 1 && mCb1.Annots.Count(x => x.Kind == "CBTEXT") == 1);
            Check("concealed beam: none at exactly 180 in", Pipeline.Run(Rect(180, 100, 8), sCb).Annots.Count(x => x.Kind == "CB") == 0);
            var pCb2 = Pipeline.Run(Rect(800, 100, 8), sCb).Panels.Where(p => p.Face.Cls == FaceClass.Slab).ToList();
            Check("concealed beam: a span still over the limit is divided until none is", pCb2.Count == 8 && pCb2.All(p => X(p).L <= 180), $"{pCb2.Count} panels");
            Check("rules: a span measured a hair under 144 in still matches a rule", Lab144());
            var sFit = new CrankSettings { MoveBarsToFit = true };
            var imFit = new InputModel();
            AddBox(imFit, 0, 0, 120, 60, "panel");
            AddBox(imFit, -8, -8, 128, 68, "ring");
            imFit.Columns.Add(new List<V2> { new V2(55, 31), new V2(65, 31), new V2(65, 68), new V2(55, 68) });
            var pFit = Pipeline.Run(imFit, sFit).Panels.Where(p => p.Face.Cls == FaceClass.Slab).ToList();
            Check("move to fit: bars clear the notch on another line, with a reason", pFit.Count == 1 && X(pFit[0]).Eligible && X(pFit[0]).Reason.Contains("moved") &&
                  !X(pFit[0]).Bars.Any(bb => Crosses(bb, q => q.X > 55.01 && q.X < 64.99 && q.Y > 31.01 && q.Y < 59.99)), pFit.Count == 1 ? X(pFit[0]).Reason : $"{pFit.Count} panels");
            Check("concealed beam: off unless set", Pipeline.Run(Rect(300, 100, 8), s).Annots.Count == 0);
            Check("concealed beam: not on a span with a free end", Pipeline.Run(EdgeStripLong(), sCb).Annots.Count(x => x.Kind == "CB") == 0);
            Check("roles: the concealed beam layer is plugin output, not structure", LayerRoles.Resolve(s.ConcealedBeamLayer, null, s) == null);

            // Bar sizes by the longer span: 10 ft and under 8 both ways; over 10 ft 10 along the shorter span; over 16 ft 12.
            // A dimension along a span names the bars it crosses, so the one along the longer span shows the bigger bar.
            var sBar = CrankSettings.Standard(); sBar.ConcealedBeamSpanIn = 0;
            string Lab(double w, double h, string tag) => Pipeline.Run(Rect(w, h, 8), sBar).Annots.FirstOrDefault(x => x.Tag.EndsWith(tag))?.Text ?? "";
            Check("bar sizes: 90 x 60 is one Bothways label, 8 mm", Lab(90, 60, "-label").Contains("Bothways") && Lab(90, 60, "-label").Contains("8%%C") && Lab(90, 60, "-distribution") == "", Lab(90, 60, "-label"));
            Check("bar sizes: exactly 120 in is 8 mm each way, dimensioned", Lab(120, 110, "X-distribution").Contains("8%%C") && Lab(120, 110, "Y-distribution").Contains("8%%C"), Lab(120, 110, "X-distribution"));
            Check("bar sizes: 150 x 100, bars along the short span are 10 mm", Lab(150, 100, "X-distribution").Contains("10%%C") && Lab(150, 100, "Y-distribution").Contains(";8%%C"), Lab(150, 100, "X-distribution") + " / " + Lab(150, 100, "Y-distribution"));
            Check("bar sizes: 14 ft still gives 10 mm", Lab(168, 100, "X-distribution").Contains("10%%C"), Lab(168, 100, "X-distribution"));
            Check("bar sizes: up to 240 in, 10 mm along the short span and 8 mm the other way", Lab(200, 100, "X-distribution").Contains("10%%C") && Lab(200, 100, "Y-distribution").Contains(";8%%C"), Lab(200, 100, "X-distribution") + " / " + Lab(200, 100, "Y-distribution"));

            // The architect's rules: bend, straight limit, separate bars, extra bars, concealed beam.
            var sArch = CrankSettings.Standard(); sArch.ConcealedBeamSpanIn = 0;
            Check("bend: the standard keeps L/4 exact", Near(Pipeline.BendStation(30.5, sArch), 30.5, 1e-9));
            var sNoRun = Pipeline.Run(EdgeStrip(), sArch).Panels.Where(p => p.Face.Cls == FaceClass.Slab).SelectMany(p => p.Spans).ToList();
            Check("edge strip: cranked bars run on through a shallow edge strip", sNoRun.Any(x => x.Beyond1 == "EDGE" || x.Beyond2 == "EDGE"));
            var pArch = Pipeline.Run(Rect(150, 60, 8), sArch).Panels.First(p => p.Face.Cls == FaceClass.Slab);
            Check("straight: under 8 ft straight, the other way bent", Y(pArch).Bars.All(b => b.Kind == "STRAIGHT") && X(pArch).Bars.Any(b => b.Kind == "CRANK"));
            var p95 = Pipeline.Run(Rect(99, 99, 8), sArch).Panels.First(p => p.Face.Cls == FaceClass.Slab);
            var p96 = Pipeline.Run(Rect(100, 100, 8), sArch).Panels.First(p => p.Face.Cls == FaceClass.Slab);
            Check("straight: under 100 in is straight, exactly 100 in is bent", X(p95).Bars.All(b => b.Kind == "STRAIGHT") && X(p96).Bars.Any(b => b.Kind == "CRANK"));
            var sOneWay = CrankSettings.Standard(); sOneWay.ConcealedBeamSpanIn = 0; sOneWay.StraightShortSpanWhenLongOverShort = 2.1;
            var pOneWay = Pipeline.Run(Rect(234, 104, 8), sOneWay).Panels.First(p => p.Face.Cls == FaceClass.Slab);
            Check("straight: the one-way option makes a short span straight, its long span bent", Y(pOneWay).Bars.All(b => b.Kind == "STRAIGHT") && X(pOneWay).Bars.Any(b => b.Kind == "CRANK"));
            var pTwoWay = Pipeline.Run(Rect(200, 104, 8), sArch).Panels.First(p => p.Face.Cls == FaceClass.Slab);
            Check("straight: a two-way panel is bent both ways", Y(pTwoWay).Bars.Any(b => b.Kind == "CRANK") && X(pTwoWay).Bars.Any(b => b.Kind == "CRANK"));
            var sNarrow = CrankSettings.Standard(); sNarrow.ConcealedBeamSpanIn = 0; sNarrow.StraightBarsMaxLongSideIn = 128; sNarrow.StraightBarsMaxShortSideIn = 54;
            var pNarrow = Pipeline.Run(Rect(128, 54, 8), sNarrow).Panels.First(p => p.Face.Cls == FaceClass.Slab);
            var pWider = Pipeline.Run(Rect(128, 55, 8), sNarrow).Panels.First(p => p.Face.Cls == FaceClass.Slab);
            Check("straight: the option makes a panel up to 128 x 54 in straight both ways, a wider one is bent along its length", pNarrow.Spans.SelectMany(x => x.Bars).All(b => b.Kind == "STRAIGHT") && X(pWider).Bars.Any(b => b.Kind == "CRANK"));
            InputModel Through(params double[][] neighbours)
            {
                var im = new InputModel();
                AddBox(im, -8, -8, 206, 128, "ring"); AddBox(im, 0, 0, 150, 120, "a");
                foreach (var n in neighbours) AddBox(im, 158, n[0], 198, n[1], "b");
                return im;
            }
            var sThrough = CrankSettings.Standard(); sThrough.ConcealedBeamSpanIn = 0; sThrough.CrankThroughNeighbourBelowIn = 50; sThrough.BendRoundToIn = 0;
            var pThrough = Pipeline.Run(Through(new[] { 0.0, 120 }), sThrough).Panels.First(p => p.Face.Cls == FaceClass.Slab && p.Face.LongSide > 100);
            Check("through: the standard runs on through a shallow neighbour", X(Pipeline.Run(Through(new[] { 0.0, 120 }), sArch).Panels.First(p => p.Face.Cls == FaceClass.Slab && p.Face.LongSide > 100)).Beyond2 == "THROUGH");
            Check("through: with the option, a crank runs on to the far support of a shallow neighbour across its whole width", X(pThrough).Beyond2 == "THROUGH" && Near(X(pThrough).Bars.First(b => b.Kind == "CRANK").Pts.Max(q => q.X), 206, 0.01), X(pThrough).Beyond2);
            Check("through: its own bend stays at L/4 of its own span", Near(X(pThrough).BendEndA, 37.5, 0.01), $"{X(pThrough).BendEndA:0.##}");
            InputModel Gapped(double gapTo)
            {
                // Two panels under one beam, whose lower face has a gap over the left panel.
                var im = new InputModel();
                AddBox(im, -8, -8, 278, 128, "ring");
                foreach (var (x0, x1) in new[] { (0.0, 130.0), (138.0, 270.0) })
                {
                    im.Segs.Add(new InSeg(new V2(x0, 0), new V2(x1, 0), Role.Beam, "bottom"));
                    im.Segs.Add(new InSeg(new V2(x0, 0), new V2(x0, 120), Role.Beam, "side"));
                    im.Segs.Add(new InSeg(new V2(x1, 0), new V2(x1, 120), Role.Beam, "side"));
                    if (x0 > 0) { im.Segs.Add(new InSeg(new V2(x0, 120), new V2(x1, 120), Role.Beam, "top")); continue; }
                    im.Segs.Add(new InSeg(new V2(x0, 120), new V2(60, 120), Role.Beam, "top"));
                    im.Segs.Add(new InSeg(new V2(gapTo, 120), new V2(x1, 120), Role.Beam, "top"));
                }
                return im;
            }
            var mGap = Pipeline.Run(Gapped(66), sArch);
            Check("beam gap: a 6 in gap is joined and the panel keeps both supports", mGap.Diag.Any(x => x.StartsWith("Joined 1 short gap")) && mGap.Panels.Any(p => p.Face.Cls == FaceClass.Slab && Near(p.Face.LongSide, 130, 0.01) && Near(p.Face.ShortSide, 120, 0.01) && Y(p).Bars.Any(b => b.Kind == "CRANK")), string.Join(" | ", mGap.Diag.Where(x => x.StartsWith("Joined") || x.StartsWith("GAP")).Take(2)));
            var mWide = Pipeline.Run(Gapped(90), sArch);
            Check("beam gap: a 30 in gap is a real break and stays open", !mWide.Diag.Any(x => x.StartsWith("Joined")));
            var sNoBridge = CrankSettings.Standard(); sNoBridge.ConcealedBeamSpanIn = 0; sNoBridge.BridgeBeamGapsUpToIn = 0;
            Check("beam gap: off reports the gap and joins nothing", Pipeline.Run(Gapped(66), sNoBridge).Diag.Any(x => x.StartsWith("GAP")) && !Pipeline.Run(Gapped(66), sNoBridge).Diag.Any(x => x.StartsWith("Joined")));
            var pBeside = Pipeline.Run(Through(new[] { 0.0, 50 }, new[] { 58.0, 120 }), sThrough).Panels.First(p => p.Face.Cls == FaceClass.Slab && p.Face.LongSide > 100);
            Check("through: a shallow neighbour beside only part of the width does not take the bars", X(pBeside).Beyond2 != "THROUGH", X(pBeside).Beyond2);
            var imRun = new InputModel();
            AddBox(imRun, 0, 0, 60, 50, "a"); AddBox(imRun, 68, 0, 150, 50, "b"); AddBox(imRun, -8, -8, 158, 58, "ring");
            var mRun = Pipeline.Run(imRun, sArch);
            var pRun = mRun.Panels.Where(p => p.Face.Cls == FaceClass.Slab).OrderBy(p => p.Face.Centroid.X).ToList();
            Check("shared bars: small panels in a row share one pair and one label", pRun.Count == 2 && pRun.Sum(p => X(p).Bars.Count) == 2 && mRun.Annots.Count(x => x.Tag.EndsWith("-label")) == 1 && mRun.Annots.Any(x => x.Tag == pRun[1].Id + "-label"), $"{pRun.Count} panels, X bars {string.Join("/", pRun.Select(p => X(p).Bars.Count))}, labels on {string.Join(",", mRun.Annots.Where(x => x.Tag.EndsWith("-label")).Select(x => x.Tag))}, panels {string.Join(",", pRun.Select(p => p.Id))}");
            var sOwn = CrankSettings.Standard(); sOwn.ConcealedBeamSpanIn = 0; sOwn.StraightBarsAcrossNeighbours = false;
            var mSep = Pipeline.Run(Confirmed(TwoBay(0, 8, 8, false, false, false), new V2(30, 25)), sOwn);
            Check("bars: off, every panel has its own bars", mSep.Panels.Where(p => p.Face.Cls == FaceClass.Slab).All(p => p.Spans.Where(x => x.L > 0).All(x => x.Bars.Count > 0 && !x.Reason.StartsWith("covered"))));
            var pOut = Pipeline.Run(Rect(150, 120, 8), sArch).Panels.First(p => p.Face.Cls == FaceClass.Slab);
            var xOut = X(pOut).Bars.Where(b => b.Kind == "EXTRA").ToList();
            Check("extra bar: at an outer edge, reaching the bend", xOut.Count == 2 && xOut.All(b => Near(b.Pts[0].Dist(b.Pts[1]), 8 + X(pOut).BendEndA, 0.05)), $"{xOut.Count} extras");
            var mClr = Pipeline.Run(Rect(90, 60, 8), sArch);
            var pSolid = Pipeline.Run(Rect(150, 120, 8), sArch).Panels.First(p => p.Face.Cls == FaceClass.Slab);
            Check("extra bar: solid, while the crank has its dashed part", X(pSolid).Bars.Where(b => b.Kind == "EXTRA").All(b => b.Linetype == "") && X(pSolid).Bars.Where(b => b.Kind == "CRANK").All(b => b.Linetype == "HIDDEN"));
            var mBand = Pipeline.Run(Rect(300, 100, 8), CrankSettings.Standard());
            var cbBand = mBand.Annots.First(x => x.Kind == "CB");
            double bandLo = cbBand.Poly.Min(q => q.X), bandHi = cbBand.Poly.Max(q => q.X);
            var yBars = mBand.Panels.First(p => p.Face.Cls == FaceClass.Slab).Spans.First(x => x.Dir == "Y").Bars;
            Check("concealed beam: bars along it keep clear", yBars.Count > 0 && yBars.All(b => b.Pts.All(q => q.X < bandLo - 3 || q.X > bandHi + 3)), string.Join(" ", yBars.SelectMany(b => b.Pts).Select(q => q.X.ToString("0.#"))));
            var imGrow = Rect(100, 80, 8);
            V2 gMn = new V2(10, 10), gMx = new V2(90, 70);
            Check("scope: grows to the structure it cuts", Pipeline.GrowScope(imGrow, new V2(10, 10), new V2(90, 70), sArch, 1, ref gMn, ref gMx) && Near(gMn.X, -9, 0.01) && Near(gMx.X, 109, 0.01) && Near(gMx.Y, 89, 0.01), $"{gMn} {gMx}");
            Check("scope: stops growing once it holds everything", !Pipeline.GrowScope(imGrow, new V2(10, 10), new V2(90, 70), sArch, 1, ref gMn, ref gMx));
            V2 capMn = new V2(50, 40), capMx = new V2(51, 41);
            var sCap = CrankSettings.Standard(); sCap.ScopeGrowMaxIn = 20;
            Pipeline.GrowScope(imGrow, new V2(50, 40), new V2(51, 41), sCap, 1, ref capMn, ref capMx);
            Check("scope: never grows past its limit", Near(capMn.X, 30, 0.01) && Near(capMx.X, 71, 0.01), $"{capMn} {capMx}");
            var imStack = new InputModel();
            AddBox(imStack, 0, 0, 140, 120, "a"); AddBox(imStack, -8, -8, 148, 128, "a ring");
            AddBox(imStack, 0, 136, 134, 256, "b"); AddBox(imStack, -8, 128, 142, 264, "b ring");
            var sStack = CrankSettings.Standard(); sStack.ConcealedBeamSpanIn = 0; sStack.StackedPanelsShareDetail = true;
            var pStack = Pipeline.Run(imStack, sStack).Panels.Where(p => p.Face.Cls == FaceClass.Slab && p.Face.LongSide > 100).OrderBy(p => p.Face.Centroid.Y).ToList();
            Check("stacked panels: bends line up at the smaller station", pStack.Count == 2 && Near(X(pStack[0]).BendEndA, 33.5, 0.01) && Near(X(pStack[1]).BendEndA, 33.5, 0.01), string.Join("/", pStack.Select(p => $"{X(p).BendEndA:0.##}")));
            var sNoStack = CrankSettings.Standard(); sNoStack.ConcealedBeamSpanIn = 0; sNoStack.StackedPanelsShareDetail = false;
            var pOwn = Pipeline.Run(imStack, sNoStack).Panels.Where(p => p.Face.Cls == FaceClass.Slab && p.Face.LongSide > 100).OrderBy(p => p.Face.Centroid.Y).ToList();
            Check("stacked panels: off keeps each panel's own bend", pOwn.Count == 2 && Near(X(pOwn[0]).BendEndA, 35, 0.01) && Near(X(pOwn[1]).BendEndA, 33.5, 0.01), string.Join("/", pOwn.Select(p => $"{X(p).BendEndA:0.##}")));
            var imStrip = new InputModel();
            AddBox(imStrip, 0, -60, 60, 87, "left"); AddBox(imStrip, 214, -60, 274, 87, "right"); AddBox(imStrip, 68, 0, 206, 27, "strip");
            AddBox(imStrip, 68, 35, 206, 87, "above"); AddBox(imStrip, 68, -60, 206, -8, "below"); AddBox(imStrip, -8, -68, 282, 95, "ring");
            var sStrip = CrankSettings.Standard(); sStrip.ConcealedBeamSpanIn = 0; sStrip.StraightBarsAcrossNeighbours = false; sStrip.InteriorStripsStraight = true; sStrip.EdgeStripMaxDepthIn = 36;
            var pStrip = Pipeline.Run(imStrip, sStrip).Panels.FirstOrDefault(p => p.Face.Cls == FaceClass.Slab && Near(p.Face.Centroid.X, 137, 1) && Near(p.Face.Centroid.Y, 13.5, 1));
            Check("interior strip: straight bars at any length", pStrip != null && X(pStrip).Bars.Count > 0 && X(pStrip).Bars.All(b => b.Kind == "STRAIGHT"), pStrip == null ? "no strip" : X(pStrip).Reason + " beyond " + X(pStrip).Beyond1 + "/" + X(pStrip).Beyond2);
            var lblClr = mClr.Annots.FirstOrDefault(x => x.Tag.EndsWith("-label"));
            Check("label: clear of the bars in a small panel", lblClr != null && !mClr.Panels.SelectMany(p => p.Spans).SelectMany(x => x.Bars).Any(b => Crosses(b, q => Math.Abs(q.X - lblClr.A.X) < 17.5 && Math.Abs(q.Y - lblClr.A.Y) < 6.9)), lblClr == null ? "none" : lblClr.A.ToString());
            var imAlong = TwoBay(0, 8, 8, false, false, false); imAlong.VoidPoints.Add(new V2(188, 48));
            int ExtrasBesideOpening(CrankSettings cs) => Pipeline.Run(imAlong, cs).Panels.First(p => p.Face.Cls == FaceClass.Slab).Spans.First(x => x.Dir == "X").Bars.Count(b => b.Kind == "EXTRA");
            var sNoOpenings = CrankSettings.Standard(); sNoOpenings.ConcealedBeamSpanIn = 0; sNoOpenings.ExtraBarsAt = "DiscontinuousEnds";
            Check("extra bar: at the outer edge only, not beside an opening", ExtrasBesideOpening(sArch) == 1 && ExtrasBesideOpening(sNoOpenings) == 1, $"{ExtrasBesideOpening(sArch)}/{ExtrasBesideOpening(sNoOpenings)}");
            var sCc = CrankSettings.Standard();
            var imCc = Rect(300, 100, 8); imCc.Columns.Add(new List<V2> { new V2(121, 100), new V2(131, 100), new V2(131, 108), new V2(121, 108) });
            var cbCc = Pipeline.Run(imCc, sCc).Annots.FirstOrDefault(x => x.Kind == "CB");
            Check("concealed beam: on a column within 2 ft of the centre", cbCc != null && Near((cbCc.Poly.Min(q => q.X) + cbCc.Poly.Max(q => q.X)) / 2, 126, 0.01), cbCc == null ? "none" : $"{cbCc.Poly.Min(q => q.X):0.##}..{cbCc.Poly.Max(q => q.X):0.##}");
            var imFar = Rect(300, 100, 8); imFar.Columns.Add(new List<V2> { new V2(120, 100), new V2(130, 100), new V2(130, 108), new V2(120, 108) });
            var cbFar = Pipeline.Run(imFar, sCc).Annots.FirstOrDefault(x => x.Kind == "CB");
            Check("concealed beam: centre when the column is over 2 ft from it, 8 in wide", cbFar != null && Near(cbFar.Poly.Min(q => q.X), 146, 0.01) && Near(cbFar.Poly.Max(q => q.X), 154, 0.01), cbFar == null ? "none" : $"{cbFar.Poly.Min(q => q.X):0.##}..{cbFar.Poly.Max(q => q.X):0.##}");
            var sBar2 = CrankSettings.Standard(); sBar2.SpanSpacings = new LabelRule[0]; sBar2.ConcealedBeamSpanIn = 0;
            var mBar2 = Pipeline.Run(Rect(150, 100, 8), sBar2);
            Check("bar sizes: no spacing rule means no label, and it is reported", !mBar2.Annots.Any(x => x.Text.Contains("@")) && mBar2.Diag.Any(x => x.StartsWith("LABELS")));

            // Concealed beam lines up with a beam framing into the panel's side, when there is one.
            var imAl = Rect(300, 100, 8);
            imAl.Segs.Add(new InSeg(new V2(100, 108), new V2(100, 140), Role.Beam, "side")); imAl.Segs.Add(new InSeg(new V2(108, 108), new V2(108, 140), Role.Beam, "side"));
            imAl.Segs.Add(new InSeg(new V2(100, 140), new V2(108, 140), Role.Beam, "side"));
            var cbAl = Pipeline.Run(imAl, new CrankSettings { ConcealedBeamSpanIn = 180, ConcealedBeamPosition = "AlignToBeam" }).Annots.FirstOrDefault(x => x.Kind == "CB");
            Check("concealed beam: aligned with a side beam", cbAl != null && Near(cbAl.Poly.Min(q => q.X), 100, 0.01) && Near(cbAl.Poly.Max(q => q.X), 108, 0.01), cbAl == null ? "none" : $"{cbAl.Poly.Min(q => q.X):0.##}..{cbAl.Poly.Max(q => q.X):0.##}");
            var cbFb = Pipeline.Run(Rect(300, 100, 8), new CrankSettings { ConcealedBeamSpanIn = 180, ConcealedBeamPosition = "AlignToBeam" }).Annots.FirstOrDefault(x => x.Kind == "CB");
            Check("concealed beam: centre when no beam frames in", cbFb != null && Near((cbFb.Poly.Min(q => q.X) + cbFb.Poly.Max(q => q.X)) / 2, 150, 0.01));
            var mDraw = Pipeline.Run(Rect(300, 100, 8), new CrankSettings { ConcealedBeamSpanIn = 180, ConcealedBeamDrawOnly = true });
            Check("concealed beam: drawn only leaves the panel whole", mDraw.Annots.Count(x => x.Kind == "CB") == 1 && mDraw.Panels.Count(p => p.Face.Cls == FaceClass.Slab) == 1);
            var mStr = Pipeline.Run(Rect(300, 100, 8), new CrankSettings { ConcealedBeamSpanIn = 180, ConcealedBeamBarsRunStraight = true });
            var strP = mStr.Panels.Where(p => p.Face.Cls == FaceClass.Slab).OrderBy(p => p.Face.Centroid.X).ToList();
            Check("concealed beam: one straight pair across a dividing beam", strP.Count == 2 && X(strP[0]).Bars.Count == 2 && X(strP[0]).Bars.All(b => b.Kind == "STRAIGHT" && Near(b.Pts[0].Dist(b.Pts[1]), 316, 0.05)) && X(strP[1]).Bars.Count == 0);

            // Straight bars: span limit, free edges, neighbouring panels.
            var sSt = new CrankSettings { StraightBarsMaxSpanIn = 96, StraightBarsAcrossNeighbours = true };
            var pSt = Pipeline.Run(Confirmed(Rect(150, 60, 8), new V2(30, 25)), sSt).Panels.First(p => p.Face.Cls == FaceClass.Slab);
            Check("straight limit: short direction straight, long direction cranked", Y(pSt).Bars.All(b => b.Kind == "STRAIGHT") && X(pSt).Bars.Any(b => b.Kind == "CRANK"));

            // The learner reads a pattern from reference bars and never copies their positions.
            var imRef = TwoBay(0, 8, 8, false, false, false);
            var refCurves = new List<List<V2>>
            {
                new List<V2> { new V2(-8, 50), new V2(27.69, 50), new V2(30, 46.73), new V2(128, 46.73) },
                new List<V2> { new V2(128, 50.54), new V2(92.31, 50.54), new V2(90, 53.81), new V2(-8, 53.81) },
                new List<V2> { new V2(60, -8), new V2(60, 21.69), new V2(63.27, 24), new V2(60 + 3.27, 104) },
                new List<V2> { new V2(60.54, 104), new V2(60.54, 74.31), new V2(57.27, 72), new V2(57.27, -8) },
            };
            var logL = new List<string>();
            var sL = StyleLearner.Learn(imRef, refCurves, new List<(V2, string)>(), new List<(V2, V2, double, string)>(), new CrankSettings(), logL);
            Check("learner: reads mirrored jogs and the bend end at L/4", sL.JogPattern == "Mirrored" && sL.BendAnchor == "End", string.Join(" ", logL));
            var mL = Pipeline.Run(TwoBay(0, 8, 8, false, false, false), sL);
            var lX = X(mL.Panels.Where(p => p.Face.Cls == FaceClass.Slab).OrderBy(p => p.Face.Centroid.X).First());
            Check("learner: bars follow the rule, not the reference's position", lX.Eligible && !refCurves.Any(c => c[0].Dist(lX.Bars[0].Pts[0]) < 0.01));
            var chained = StyleLearner.Chain(new[] { new List<V2> { new V2(0, 0), new V2(10, 0), new V2(12, 3) }, new List<V2> { new V2(12.1, 3), new V2(50, 3) } }, 0.3);
            Check("learner: joins a crank drawn in two pieces", chained.Count == 1 && chained[0].Count == 4);

            // Opening crosses on a layer without a role (Sample 3: layer 0).
            var im30 = TwoBay(0, 8, 8, false, false, false);
            im30.LooseLines.Add((new V2(128, 0), new V2(248, 96))); im30.LooseLines.Add((new V2(128, 96), new V2(248, 0)));
            Check("cross on a layer without a role marks an opening", Pipeline.Run(im30, s).Panels.Count(p => p.Face.Cls == FaceClass.Opening) == 1);
            var im31 = TwoBay(0, 8, 8, false, false, false);
            im31.LooseLines.Add((new V2(180, 40), new V2(196, 56))); im31.LooseLines.Add((new V2(180, 56), new V2(196, 40)));
            Check("small mark on a layer without a role is not an opening", Pipeline.Run(im31, s).Panels.Count(p => p.Face.Cls == FaceClass.Opening) == 0);
            var im32 = TwoBay(0, 8, 8, false, false, false);
            im32.LooseLines.Add((new V2(128, 48), new V2(248, 48))); im32.LooseLines.Add((new V2(188, 0), new V2(188, 96)));
            Check("axis-aligned cross lines are not an opening", Pipeline.Run(im32, s).Panels.Count(p => p.Face.Cls == FaceClass.Opening) == 0);

            // Auto-confirmation: a small cell gets bars only when the drawing itself marks an opening elsewhere.
            InputModel SmallCellAndBay()
            {
                var im = Rect(60, 50, 8);
                AddBox(im, 200, 0, 320, 96, "bay");
                AddBox(im, 192, -8, 328, 104, "ring");
                return im;
            }
            Panel Cell(Model mm) => mm.Panels.FirstOrDefault(p => p.Face.Contains(new V2(30, 25)));
            var im33 = SmallCellAndBay();
            im33.LooseLines.Add((new V2(200, 0), new V2(320, 96))); im33.LooseLines.Add((new V2(200, 96), new V2(320, 0)));
            var c33 = Cell(Pipeline.Run(im33, s));
            Check("auto-confirm: marked opening elsewhere gives the small cell bars, with a note",
                  c33 != null && c33.Spans.All(x => x.Eligible) && c33.Notes.Any(x => x.StartsWith("AUTO-CONFIRMED")), c33 == null ? "no panel" : X(c33).Reason);
            var im34 = SmallCellAndBay();
            im34.LooseLines.AddRange(im33.LooseLines);
            var c34 = Cell(Pipeline.Run(im34, new CrankSettings { AutoConfirmSmallCellsWhenOpeningsMarked = false }));
            Check("auto-confirm: can be switched off", c34 != null && c34.Spans.All(x => x.Bars.Count == 0 && x.Reason.StartsWith("unconfirmed")));
            var c35 = Cell(Pipeline.Run(SmallCellAndBay(), s));
            Check("auto-confirm: no marked opening keeps the cell unconfirmed", c35 != null && c35.Spans.All(x => x.Bars.Count == 0 && x.Reason.StartsWith("unconfirmed")));
            var im36 = SmallCellAndBay();
            im36.VoidPoints.Add(new V2(260, 48));
            var c36 = Cell(Pipeline.Run(im36, s));
            Check("auto-confirm: a CRANKVOID decision is not drawing evidence", c36 != null && c36.Spans.All(x => x.Bars.Count == 0 && x.Reason.StartsWith("unconfirmed")));
            var im37 = SmallCellAndBay();
            im37.LooseLines.AddRange(im33.LooseLines);
            im37.VoidPoints.Add(new V2(30, 25));
            var c37 = Cell(Pipeline.Run(im37, s));
            Check("auto-confirm: CRANKVOID Void still excludes the cell", c37 != null && c37.Face.Cls == FaceClass.Opening && c37.Spans.Count == 0);

            // An extra bar that does not fit is dropped; the cranks stay (16 in panel, extras would be 8.08 in off centre).
            var s29 = new CrankSettings { MaxBeamWidthIn = 10 };
            var p29 = Pipeline.Run(Rect(200, 16, 8), s29).Panels.Where(p => p.Face.Cls == FaceClass.Slab).ToList();
            Check("extra bar rejected: cranks stay, extra dropped with a reason", p29.Count == 1 && X(p29[0]).Bars.Count(b => b.Kind == "CRANK") == 2 &&
                  X(p29[0]).Bars.Count(b => b.Kind == "EXTRA") == 0 && X(p29[0]).Reason.Contains("extra bar omitted"), p29.Count == 1 ? X(p29[0]).Reason : $"{p29.Count} panels");

            log.Add($"Self-test: {pass} passed, {fail} failed.");
            return log;
        }

        // 120 x 120 panel with 8 in beams; a 24 in strip above the top beam ends at a free edge (y = 152).
        static InputModel EdgeStrip(double depth = 24)
        {
            var im = new InputModel();
            double top = 128 + depth;
            AddBox(im, 0, 0, 120, 120, "main");
            AddBox(im, 0, 128, 120, top, "strip");
            im.Segs.Add(new InSeg(new V2(-8, -8), new V2(128, -8), Role.Beam, "outerBottom"));
            im.Segs.Add(new InSeg(new V2(128, -8), new V2(128, top), Role.Beam, "outerRight"));
            im.Segs.Add(new InSeg(new V2(128, top), new V2(-8, top), Role.SlabEdge, "slabEdge"));
            im.Segs.Add(new InSeg(new V2(-8, top), new V2(-8, -8), Role.Beam, "outerLeft"));
            return im;
        }

        static bool Lab144()
        {
            var st = CrankSettings.Standard(); st.ConcealedBeamSpanIn = 0;
            var m = Pipeline.Run(Rect(144 - 1e-5, 100, 8), st);
            return m.Annots.Any(x => x.Tag.EndsWith("X-distribution") && x.Text.Contains("10%%C @ 6")) && !m.Diag.Any(x => x.StartsWith("LABELS"));
        }

        // A 100 x 300 panel: bottom and side beams, and a slab edge along the top with no beam.
        static InputModel EdgeStripLong()
        {
            var im = new InputModel();
            foreach (var (a, b) in new[] { (new V2(-8, -8), new V2(108, -8)), (new V2(0, 0), new V2(100, 0)), (new V2(-8, -8), new V2(-8, 300)), (new V2(0, 0), new V2(0, 300)), (new V2(100, 0), new V2(100, 300)), (new V2(108, -8), new V2(108, 300)) })
                im.Segs.Add(new InSeg(a, b, Role.Beam, "grid"));
            im.Segs.Add(new InSeg(new V2(-8, 300), new V2(108, 300), Role.SlabEdge, "edge"));
            return im;
        }

        // A panel 0..y1 with horizontal bands y1..y2, y2..y3, y3..y4 above it, on a beam grid (x = -8, 0, 120, 128).
        static InputModel Bands(double y1, double y2, double y3, double y4)
        {
            var im = new InputModel();
            foreach (double y in new[] { -8, 0, y1, y2, y3, y4 }) im.Segs.Add(new InSeg(new V2(-8, y), new V2(128, y), Role.Beam, "h"));
            foreach (double x in new double[] { -8, 0, 120, 128 }) im.Segs.Add(new InSeg(new V2(x, -8), new V2(x, y4), Role.Beam, "v"));
            return im;
        }

        static bool Near(double a, double b, double tol) => Math.Abs(a - b) <= tol;

        static InputModel Confirmed(InputModel im, V2 p) { im.SlabPoints.Add(p); return im; }

        // True if any point along the bar (sampled every 0.25 in) satisfies the predicate.
        static bool Crosses(Bar b, Func<V2, bool> inside)
        {
            for (int i = 0; i + 1 < b.Pts.Count; i++)
            {
                int n = Math.Max(1, (int)(b.Pts[i].Dist(b.Pts[i + 1]) / 0.25));
                for (int k = 0; k <= n; k++) if (inside(b.Pts[i] + (b.Pts[i + 1] - b.Pts[i]) * ((double)k / n))) return true;
            }
            return false;
        }

        sealed class FakeSink : IOutputSink
        {
            public readonly List<string> Items = new List<string>();
            public int EraseOwn(string kind) => Items.RemoveAll(x => x == kind);
            public void AddBar(string tag, Bar bar) => Items.Add("CRANK");
            public void AddAnnot(Annot annot) => Items.Add("CRANK");
        }

        // Single clear panel w x h surrounded by beams of width bw (faces only).
        static InputModel Rect(double w, double h, double bw)
        {
            var im = new InputModel();
            AddBox(im, 0, 0, w, h, "panel");
            AddBox(im, -bw, -bw, w + bw, h + bw, "outer");
            for (int i = 0; i < 4; i++)
            {
                double x = i % 2 == 0 ? -bw : w, y = i < 2 ? -bw : h;
                im.Columns.Add(new List<V2> { new V2(x, y), new V2(x + bw, y), new V2(x + bw, y + bw), new V2(x, y + bw) });
            }
            return im;
        }

        // Two bays 120 x 96 clear; perimeter beam width pw, middle beam width mw.
        static InputModel TwoBay(double rotDeg, double pw, double mw, bool fragment, bool frame, bool cross)
        {
            var im = new InputModel();
            double w = 120, h = 96, x2 = w + mw;
            AddBox(im, 0, 0, w, h, "bay1", fragment);
            AddBox(im, x2, 0, x2 + w, h, "bay2", fragment);
            double l = -pw, r = x2 + w + pw, b = -pw, t = h + pw;
            im.Segs.Add(new InSeg(new V2(l, b), new V2(r, b), Role.Beam, "outerBottom"));
            im.Segs.Add(new InSeg(new V2(r, b), new V2(r, t), Role.Beam, "outerRight"));
            im.Segs.Add(new InSeg(new V2(r, t), new V2(l, t), Role.Beam, "outerTop"));
            im.Segs.Add(new InSeg(new V2(l, t), new V2(l, b), Role.Beam, "outerLeft"));
            // Middle beam faces are the bay edges; close the strip ends to the perimeter strip.
            foreach (double x in new[] { 0.0, w, x2, x2 + w })
                im.Columns.Add(new List<V2> { new V2(x - 6, -pw), new V2(x + 6, -pw), new V2(x + 6, 0), new V2(x - 6, 0) });
            if (frame)
            {
                double fl = l - 200, fr = r + 200, fb = b - 200, ft = t + 300;
                im.Segs.Add(new InSeg(new V2(fl, fb), new V2(fr, fb), Role.Wall, "frame"));
                im.Segs.Add(new InSeg(new V2(fr, fb), new V2(fr, ft), Role.Wall, "frame"));
                im.Segs.Add(new InSeg(new V2(fr, ft), new V2(fl, ft), Role.Wall, "frame"));
                im.Segs.Add(new InSeg(new V2(fl, ft), new V2(fl, fb), Role.Wall, "frame"));
            }
            if (cross)
            {
                im.Segs.Add(new InSeg(new V2(x2, 0), new V2(x2 + w, h), Role.Wall, "cross"));
                im.Segs.Add(new InSeg(new V2(x2, h), new V2(x2 + w, 0), Role.Wall, "cross"));
            }
            if (rotDeg != 0)
            {
                double a = rotDeg * Math.PI / 180, c = Math.Cos(a), sn = Math.Sin(a);
                V2 R(V2 p) => new V2(p.X * c - p.Y * sn, p.X * sn + p.Y * c);
                foreach (var sg in im.Segs) { sg.A = R(sg.A); sg.B = R(sg.B); }
                for (int i = 0; i < im.Columns.Count; i++) im.Columns[i] = im.Columns[i].Select(R).ToList();
            }
            return im;
        }

        static void AddBox(InputModel im, double x0, double y0, double x1, double y1, string src, bool fragment = false)
        {
            var c = new[] { new V2(x0, y0), new V2(x1, y0), new V2(x1, y1), new V2(x0, y1) };
            for (int i = 0; i < 4; i++)
            {
                V2 a = c[i], b = c[(i + 1) % 4];
                if (fragment)
                {
                    // Split into two pieces with a 0.02 gap and 0.004 lateral noise (below snap tolerance).
                    V2 mid = (a + b) * 0.5, dir = (b - a).Unit(), nrm = new V2(-dir.Y, dir.X);
                    im.Segs.Add(new InSeg(a, mid - dir * 0.01 + nrm * 0.004, Role.Beam, src + "_e" + i));
                    im.Segs.Add(new InSeg(mid + dir * 0.01, b, Role.Beam, src + "_e" + i));
                }
                else im.Segs.Add(new InSeg(a, b, Role.Beam, src + "_e" + i));
            }
        }
    }
}

namespace SlabCrank
{
    // ------------------------------------------------------------------ AutoCAD commands

    public class Commands
    {
        const string App = "SLABCRANK";
        const string BuildTag = "SlabCrank 1.9.2 (single-file, AutoCAD 2027 / net10.0-windows)";

        static string BaseFolder =>
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments), "SlabCrank2027");

        [CommandMethod("CRANKVERSION")]
        public void CrankVersion()
        {
            var ed = AcApp.DocumentManager.MdiActiveDocument.Editor;
            string loc = Assembly.GetExecutingAssembly().Location;
            string sha;
            using (var fs = File.OpenRead(loc)) sha = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fs));
            ed.WriteMessage($"\n{BuildTag}\nLoaded from: {loc}\nDLL timestamp: {File.GetLastWriteTime(loc):yyyy-MM-dd HH:mm:ss}\nDLL SHA-256: {sha}\n");
        }

        [CommandMethod("CRANKSELFTEST")]
        public void CrankSelfTest()
        {
            var ed = AcApp.DocumentManager.MdiActiveDocument.Editor;
            foreach (var line in SelfTest.RunAll()) ed.WriteMessage("\n" + line);
            ed.WriteMessage("\n");
        }

        [CommandMethod("CRANKSCOPE")]
        public void CrankScope()
        {
            var doc = AcApp.DocumentManager.MdiActiveDocument; var ed = doc.Editor; var db = doc.Database;
            // Object snap would pull a corner onto the nearest beam, and a scope on a beam cuts the structure.
            object osmode = AcApp.GetSystemVariable("OSMODE");
            PromptPointResult p1, p2;
            try
            {
                AcApp.SetSystemVariable("OSMODE", (short)(Convert.ToInt32(osmode) | 16384));
                p1 = ed.GetPoint(new PromptPointOptions("\nFirst corner around the structural drawing: "));
                if (p1.Status != PromptStatus.OK) return;
                p2 = ed.GetCorner(new PromptCornerOptions("\nOpposite corner: ", p1.Value));
                if (p2.Status != PromptStatus.OK) return;
            }
            finally { AcApp.SetSystemVariable("OSMODE", osmode); }
            var ucs = ed.CurrentUserCoordinateSystem;
            Point3d a = p1.Value.TransformBy(ucs), b = p2.Value.TransformBy(ucs);
            if (Math.Abs(a.X - b.X) < 1e-6 || Math.Abs(a.Y - b.Y) < 1e-6) { ed.WriteMessage("\nScope has zero size; nothing saved.\n"); return; }
            using (doc.LockDocument())
            using (var tr = db.TransactionManager.StartTransaction())
            {
                var store = Store(tr, db, true);
                WriteXrec(tr, store, "SCOPE", new ResultBuffer(
                    new TypedValue((int)DxfCode.XCoordinate, new Point3d(Math.Min(a.X, b.X), Math.Min(a.Y, b.Y), 0)),
                    new TypedValue((int)DxfCode.XCoordinate, new Point3d(Math.Max(a.X, b.X), Math.Max(a.Y, b.Y), 0))));
                tr.Commit();
            }
            ed.WriteMessage($"\nScope saved: {Math.Abs(a.X - b.X):0.##} x {Math.Abs(a.Y - b.Y):0.##} drawing units. Run CRANKINSPECT next.\n");
        }

        [CommandMethod("CRANKINSPECT")]
        public void CrankInspect() => Execute("CRANKINSPECT", draw: false);

        [CommandMethod("CRANKGENERATE")]
        public void CrankGenerate() => Execute("CRANKGENERATE", draw: true);

        [CommandMethod("CRANKCLEAR")]
        public void CrankClear()
        {
            var doc = AcApp.DocumentManager.MdiActiveDocument; var ed = doc.Editor; var db = doc.Database;
            if (!TryGetScope(db, out V2 mn, out V2 mx)) { ed.WriteMessage("\nNo scope saved. Run CRANKSCOPE first.\n"); return; }
            using (doc.LockDocument())
            using (var tr = db.TransactionManager.StartTransaction())
            {
                int n = EraseOwn(tr, db, mn, mx, "CRANK") + EraseOwn(tr, db, mn, mx, "INSPECT");
                tr.Commit();
                ed.WriteMessage($"\nRemoved {n} SlabCrank entities inside the scope. Other entities were not touched.\n");
            }
        }

        [CommandMethod("CRANKVOID")]
        public void CrankVoid()
        {
            var doc = AcApp.DocumentManager.MdiActiveDocument; var ed = doc.Editor; var db = doc.Database;
            try
            {
                var s = LoadSettings(ed);
                if (!TryGetScope(db, out V2 mn, out V2 mx)) { ed.WriteMessage("\nNo scope saved. Run CRANKSCOPE first.\n"); return; }
                if (!GetUnits(doc, s, out double upi, out string unitNote)) return;
                GrowSavedScope(doc, s, upi, unitNote, ref mn, ref mx);
                var pr = ed.GetPoint(new PromptPointOptions("\nPick a point inside the cell: "));
                if (pr.Status != PromptStatus.OK) return;
                Point3d w = pr.Value.TransformBy(ed.CurrentUserCoordinateSystem);
                V2 pick = new V2(w.X, w.Y);

                var input = Extract(db, s, mn, mx, upi, unitNote);
                var model = Pipeline.Run(input, s);
                if (model.Fatal != null) { ed.WriteMessage("\n" + model.Fatal + "\n"); return; }
                var panel = model.Panels.FirstOrDefault(p => p.Face.Contains(pick));
                if (panel == null) { ed.WriteMessage("\nThat point is not inside a detected slab/opening cell (beam strip, column or outside).\n"); return; }

                var ko = new PromptKeywordOptions($"\n{panel.Id} is {panel.Face.Cls}{(panel.NeedsReview && !panel.Confirmed ? " (unconfirmed)" : "")}. Mark it as");
                ko.Keywords.Add("Void"); ko.Keywords.Add("Slab"); ko.Keywords.Add("Clear");
                ko.Keywords.Default = "Void";
                var kr = ed.GetKeywords(ko);
                if (kr.Status != PromptStatus.OK) return;

                input.VoidPoints.RemoveAll(p => panel.Face.Contains(p));
                input.SlabPoints.RemoveAll(p => panel.Face.Contains(p));
                if (kr.StringResult == "Void") input.VoidPoints.Add(pick);
                else if (kr.StringResult == "Slab") input.SlabPoints.Add(pick);

                using (doc.LockDocument())
                using (var tr = db.TransactionManager.StartTransaction())
                {
                    var store = Store(tr, db, true);
                    var vals = new List<TypedValue>();
                    foreach (var p in input.VoidPoints) { vals.Add(new TypedValue((int)DxfCode.Int16, (short)1)); vals.Add(new TypedValue((int)DxfCode.XCoordinate, new Point3d(p.X, p.Y, 0))); }
                    foreach (var p in input.SlabPoints) { vals.Add(new TypedValue((int)DxfCode.Int16, (short)0)); vals.Add(new TypedValue((int)DxfCode.XCoordinate, new Point3d(p.X, p.Y, 0))); }
                    if (vals.Count == 0) vals.Add(new TypedValue((int)DxfCode.Int16, (short)-1)); // empty marker
                    WriteXrec(tr, store, "DECISIONS", new ResultBuffer(vals.ToArray()));
                    tr.Commit();
                }
                ed.WriteMessage($"\n{panel.Id}: decision '{kr.StringResult}' stored in the drawing. Re-run CRANKINSPECT / CRANKGENERATE.\n");
            }
            catch (System.Exception ex) { ed.WriteMessage($"\n[SlabCrank] CRANKVOID failed: {ex.Message}\n"); }
        }

        [CommandMethod("CRANKUNITS")]
        public void CrankUnits()
        {
            var doc = AcApp.DocumentManager.MdiActiveDocument; var ed = doc.Editor;
            if (!AskUnits(doc, out double upi)) return;
            ed.WriteMessage($"\nStored for this drawing: {upi} drawing units per inch. (INSUNITS, when set, still takes precedence.)\n");
        }

        // ---------------------------------------------------------------- inspect / generate

        void Execute(string cmd, bool draw)
        {
            var doc = AcApp.DocumentManager.MdiActiveDocument; var ed = doc.Editor; var db = doc.Database;
            var report = new StringBuilder();
            string reportPath = null;
            try
            {
                var s = LoadSettings(ed, report);
                if (!TryGetScope(db, out V2 mn, out V2 mx)) { ed.WriteMessage("\nNo scope saved. Run CRANKSCOPE first.\n"); return; }
                if (!GetUnits(doc, s, out double upi, out string unitNote)) { ed.WriteMessage("\nUnits not confirmed; the drawing was not changed.\n"); return; }
                GrowSavedScope(doc, s, upi, unitNote, ref mn, ref mx);

                var input = Extract(db, s, mn, mx, upi, unitNote);
                double u = input.UnitsPerInch;
                s = LearnStyle(db, s, input, mn, mx, upi, unitNote, report);

                var model = Pipeline.Run(input, s);
                if (model.Fatal != null)
                {
                    ed.WriteMessage($"\n{cmd}: {model.Fatal}\nThe drawing was not changed.\n");
                    report.AppendLine("STOPPED: " + model.Fatal);
                    SaveReport(s, cmd, report);
                    return;
                }
                WriteReport(report, cmd, model, s, u, mn, mx);
                reportPath = SaveReport(s, cmd, report);

                int slabs = model.Panels.Count(p => p.Face.Cls == FaceClass.Slab);
                int openings = model.Panels.Count(p => p.Face.Cls == FaceClass.Opening);
                ed.WriteMessage($"\n{cmd}: {slabs} slab panel(s), {openings} opening(s), {model.EligibleSpans} span direction(s) with bars, {model.Panels.Sum(p => p.Spans.Sum(x => x.Bars.Count))} bars.");
                foreach (var p in model.Panels)
                {
                    var f = p.Face;
                    string spans = f.Cls == FaceClass.Slab
                        ? string.Join("  ", p.Spans.Select(x => $"{x.Dir}: L={x.L / u:0.##}in {(x.Eligible ? x.Type.ToString().ToUpperInvariant() + " x" + x.Bars.Count : "skip (" + x.Reason + ")")}"))
                        : "excluded";
                    ed.WriteMessage($"\n  {p.Id} {f.Cls,-7} {spans}");
                    foreach (var note in p.Notes.Where(x => x.StartsWith("REVIEW") || x.StartsWith("AUTO-CONFIRMED"))) ed.WriteMessage($"\n        {note}");
                }
                foreach (var line in model.Diag.Where(x => x.StartsWith("SCOPE") || x.StartsWith("REJECTED") || x.StartsWith("GAP")).Take(12)) ed.WriteMessage("\n  " + line);
                ed.WriteMessage($"\nReport: {reportPath}\n");

                // Previous output is always replaced, also when nothing qualifies now (no stale bars remain).
                using (doc.LockDocument())
                using (var tr = db.TransactionManager.StartTransaction())
                {
                    EnsureRegApp(tr, db);
                    string layer = draw ? s.CrankLayer : s.InspectLayer;
                    if (!EnsureLayer(tr, db, layer, draw ? s.CrankColor : (short)4, out string layerErr))
                    { ed.WriteMessage("\n" + layerErr + " Drawing not changed.\n"); return; }
                    if (draw && model.Annots.Any(x => x.Kind == "CB") && !EnsureLayer(tr, db, s.ConcealedBeamLayer, s.ConcealedBeamColor, out layerErr))
                    { ed.WriteMessage("\n" + layerErr + " Drawing not changed.\n"); return; }
                    int removed, added;
                    if (draw)
                        (removed, added) = Generator.Apply(model, new AcadSink(tr, db, mn, mx, layer, s, u));
                    else
                    {
                        removed = EraseOwn(tr, db, mn, mx, "INSPECT");
                        var ms = (BlockTableRecord)tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForWrite);
                        added = DrawInspect(tr, ms, model, layer, s, u, new AcadSink(tr, db, mn, mx, layer, s, u, "INSPECT"));
                    }
                    tr.Commit();
                    ed.WriteMessage(draw && added == 0
                        ? $"\n{cmd}: no span qualifies; removed {removed} previous SlabCrank bars. See the report for reasons.\n"
                        : $"\n{cmd}: removed {removed} previous SlabCrank entities, added {added} on layer {layer}.\n");
                }
            }
            catch (System.Exception ex)
            {
                ed.WriteMessage($"\n[SlabCrank] {cmd} failed, no drawing changes were committed: {ex.Message}\n");
                report.AppendLine("EXCEPTION: " + ex);
                try { SaveReport(new CrankSettings(), cmd + "_error", report); } catch (System.Exception) { }
            }
        }

        // When the drawing holds a completed reference outside the scope, details the exercise in that reference's style.
        static CrankSettings LearnStyle(Database db, CrankSettings s, InputModel input, V2 mn, V2 mx, double upi, string unitNote, StringBuilder report)
        {
            if (!s.LearnFromReference) return s;
            bool Out(V2 q) => q.X < mn.X || q.X > mx.X || q.Y < mn.Y || q.Y > mx.Y;
            var curves = input.RefCurves.Where(c => c.All(Out)).ToList();
            if (curves.Count == 0) { report?.AppendLine("Style: no reference area in this drawing; using the standard settings."); return s; }
            double pad = 30 * upi;
            V2 rmn = new V2(curves.Min(c => c.Min(q => q.X)) - pad, curves.Min(c => c.Min(q => q.Y)) - pad), rmx = new V2(curves.Max(c => c.Max(q => q.X)) + pad, curves.Max(c => c.Max(q => q.Y)) + pad);
            var reference = Extract(db, s, rmn, rmx, upi, unitNote);
            var log = new List<string>();
            var learned = StyleLearner.Learn(reference, curves, input.RefTexts.Where(t => Out(t.At)).ToList(), input.RefDims.Where(d => Out(d.A)).ToList(), s, log);
            foreach (var l in log) report?.AppendLine("Style: " + l);
            return learned;
        }

        // Writes bars into model space inside the open transaction; erases only this plugin's tagged output.
        sealed class AcadSink : IOutputSink
        {
            readonly Transaction tr; readonly Database db; readonly V2 mn, mx; readonly string layer; readonly CrankSettings settings; readonly double upi; readonly string kind;
            BlockTableRecord ms;
            public AcadSink(Transaction tr, Database db, V2 mn, V2 mx, string layer, CrankSettings settings, double upi, string kind = "CRANK") { this.tr = tr; this.db = db; this.mn = mn; this.mx = mx; this.layer = layer; this.settings = settings; this.upi = upi; this.kind = kind; }
            public int EraseOwn(string kind) => Commands.EraseOwn(tr, db, mn, mx, kind);
            public void AddBar(string tag, Bar bar)
            {
                if (ms == null) ms = (BlockTableRecord)tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForWrite);
                foreach (var part in bar.Parts())
                {
                    var pl = new Polyline();
                    for (int i = 0; i < part.Pts.Count; i++) pl.AddVertexAt(i, new Point2d(part.Pts[i].X, part.Pts[i].Y), 0, 0, 0);
                    pl.Layer = layer;
                    pl.ColorIndex = 256;
                    if (!string.IsNullOrEmpty(part.Linetype) && Commands.EnsureLinetype(tr, db, part.Linetype))
                    {
                        pl.Linetype = part.Linetype;
                        pl.LinetypeScale = settings.SecondBarLinetypeScale;
                    }
                    Add(tr, ms, pl, "CRANK", tag);
                }
            }

            public void AddAnnot(Annot a)
            {
                if (ms == null) ms = (BlockTableRecord)tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForWrite);
                if (a.Kind == "CB") { AddConcealedBeam(a); return; }
                if (a.Kind == "CBTEXT")
                {
                    var t = new DBText { Position = new Point3d(a.A.X, a.A.Y + settings.LabelTextHeightIn * upi, 0), Height = settings.LabelTextHeightIn * upi, TextString = a.Text };
                    t.Layer = settings.ConcealedBeamLayer;
                    Add(tr, ms, t, "CRANK", a.Tag);
                    return;
                }
                Entity e;
                if (a.Kind == "DIM")
                {
                    var dim = new RotatedDimension(a.Rotation, new Point3d(a.A.X, a.A.Y, 0), new Point3d(a.B.X, a.B.Y, 0), new Point3d(a.Line.X, a.Line.Y, 0), a.Text, DimStyleId());
                    e = dim;
                }
                else if (a.Kind == "TEXT")
                {
                    var mt = new MText { Location = new Point3d(a.A.X, a.A.Y, 0), Contents = a.Text, Attachment = AttachmentPoint.MiddleCenter, TextHeight = settings.LabelTextHeightIn * upi, ColorIndex = settings.LabelTextColor };
                    var styles = (TextStyleTable)tr.GetObject(db.TextStyleTableId, OpenMode.ForRead);
                    if (!string.IsNullOrEmpty(settings.LabelTextStyle) && styles.Has(settings.LabelTextStyle)) mt.TextStyleId = styles[settings.LabelTextStyle];
                    e = mt;
                }
                else
                {
                    double r = settings.DotRadiusIn * upi;
                    var dot = new Polyline();
                    dot.AddVertexAt(0, new Point2d(a.A.X - r, a.A.Y), 1, 2 * r, 2 * r);
                    dot.AddVertexAt(1, new Point2d(a.A.X + r, a.A.Y), 1, 2 * r, 2 * r);
                    dot.Closed = true;
                    e = dot;
                }
                e.Layer = layer;
                if (a.Kind == "DIM") e.ColorIndex = settings.DimColor;
                if (a.Kind == "DOT") e.ColorIndex = settings.DimColor;
                Add(tr, ms, e, kind, a.Tag);
                if (a.Kind == "DIM")
                {
                    var dm = (RotatedDimension)e;
                    if (settings.DimScale > 0) dm.Dimscale = settings.DimScale;
                    if (settings.DimArrowIn > 0) dm.Dimasz = settings.DimArrowIn * upi;
                    if (settings.StationDimTextIn > 0 && a.Tag.Contains("-station")) dm.Dimtxt = settings.StationDimTextIn * upi;
                    var dimStyles = (TextStyleTable)tr.GetObject(db.TextStyleTableId, OpenMode.ForRead);
                    if (!string.IsNullOrEmpty(settings.DimTextStyle) && dimStyles.Has(settings.DimTextStyle)) dm.TextStyleId = dimStyles[settings.DimTextStyle];
                    // By block makes the lines and text take the colour set on the dimension itself.
                    if (settings.DimColor != 256)
                    {
                        var byBlock = Autodesk.AutoCAD.Colors.Color.FromColorIndex(Autodesk.AutoCAD.Colors.ColorMethod.ByBlock, 0);
                        dm.Dimclrd = byBlock; dm.Dimclre = byBlock; dm.Dimclrt = byBlock;
                    }
                }
                if (a.Kind == "DIM" && a.HasTextAt) ((Dimension)e).TextPosition = new Point3d(a.TextAt.X, a.TextAt.Y, 0);
            }

            void AddConcealedBeam(Annot a)
            {
                var pl = new Polyline();
                for (int i = 0; i < a.Poly.Count; i++) pl.AddVertexAt(i, new Point2d(a.Poly[i].X, a.Poly[i].Y), 0, 0, 0);
                pl.Closed = true;
                pl.Layer = settings.ConcealedBeamLayer;
                Add(tr, ms, pl, "CRANK", a.Tag);
                var h = new Hatch();
                ms.AppendEntity(h);
                tr.AddNewlyCreatedDBObject(h, true);
                h.Layer = settings.ConcealedBeamLayer;
                h.ColorIndex = settings.ConcealedBeamHatchColor;
                h.PatternScale = settings.ConcealedBeamHatchScale;
                h.SetHatchPattern(HatchPatternType.PreDefined, settings.ConcealedBeamHatch);
                h.AppendLoop(HatchLoopTypes.Outermost, new ObjectIdCollection { pl.ObjectId });
                h.EvaluateHatch(true);
                h.XData = new ResultBuffer(
                    new TypedValue((int)DxfCode.ExtendedDataRegAppName, App),
                    new TypedValue((int)DxfCode.ExtendedDataAsciiString, "CRANK"),
                    new TypedValue((int)DxfCode.ExtendedDataAsciiString, a.Tag));
            }

            ObjectId DimStyleId()
            {
                var t = (DimStyleTable)tr.GetObject(db.DimStyleTableId, OpenMode.ForRead);
                return !string.IsNullOrEmpty(settings.DimStyle) && t.Has(settings.DimStyle) ? t[settings.DimStyle] : db.Dimstyle;
            }
        }

        // True when the line type is available, loading it from AutoCAD's standard file if needed.
        internal static bool EnsureLinetype(Transaction tr, Database db, string name)
        {
            var lt = (LinetypeTable)tr.GetObject(db.LinetypeTableId, OpenMode.ForRead);
            if (lt.Has(name)) return true;
            try { db.LoadLineTypeFile(name, "acad.lin"); } catch (System.Exception) { return false; }
            return ((LinetypeTable)tr.GetObject(db.LinetypeTableId, OpenMode.ForRead)).Has(name);
        }

        // Panels, their centre lines and the labels the bars will carry, before any bar is drawn.
        static int DrawInspect(Transaction tr, BlockTableRecord ms, Model model, string layer, CrankSettings s, double u, IOutputSink labels)
        {
            int n = 0;
            double h = s.InspectTextHeightIn * u;
            void Outline(IList<V2> poly, short color, string tag)
            {
                var pl = new Polyline();
                for (int i = 0; i < poly.Count; i++) pl.AddVertexAt(i, new Point2d(poly[i].X, poly[i].Y), 0, 0, 0);
                pl.Closed = true; pl.Layer = layer; pl.ColorIndex = color;
                Add(tr, ms, pl, "INSPECT", tag); n++;
            }
            void Label(V2 at, string str, short color, double height)
            {
                var t = new DBText { Position = new Point3d(at.X, at.Y, 0), Height = height, TextString = str, Layer = layer, ColorIndex = color };
                Add(tr, ms, t, "INSPECT", "label"); n++;
            }
            foreach (var f in model.Faces)
            {
                if (f.Cls == FaceClass.Column) Outline(f.Poly, 5, "column");
                else if (f.Cls == FaceClass.Strip) Outline(f.Poly, f.StripKind == "WALL" ? (short)30 : (short)8, f.StripKind.ToLowerInvariant());
            }
            foreach (var p in model.Panels)
            {
                bool slab = p.Face.Cls == FaceClass.Slab;
                Outline(p.Face.Poly, slab ? (short)4 : (short)1, p.Id);
                Label(p.RefPoint + new V2(h, h * 0.4), p.Id, slab ? (short)4 : (short)1, h * 0.6);
                if (!slab) continue;
                double dy = -h * 0.8;
                if (p.Notes.Any(x => x.StartsWith("REVIEW"))) Label(p.RefPoint + new V2(h, dy), "REVIEW", 2, h * 0.6);
                if (p.Notes.Any(x => x.StartsWith("AUTO-CONFIRMED"))) Label(p.RefPoint + new V2(h, dy), "AUTO-CONFIRMED", 2, h * 0.6);
            }
            foreach (var c in model.CenterLines)
            {
                var ln = new Line(new Point3d(c.A.X, c.A.Y, 0), new Point3d(c.B.X, c.B.Y, 0)) { Layer = layer, ColorIndex = (short)4 };
                Add(tr, ms, ln, "INSPECT", c.Tag + "-centre"); n++;
            }
            foreach (var a in model.Annots.Where(x => x.Kind == "DIM" || x.Kind == "TEXT" || x.Kind == "DOT")) { labels.AddAnnot(a); n++; }
            foreach (var r in model.RejectedSegs)
            {
                var ln = new Line(new Point3d(r.A.X, r.A.Y, 0), new Point3d(r.B.X, r.B.Y, 0)) { Layer = layer, ColorIndex = 6 };
                Add(tr, ms, ln, "INSPECT", "rejected"); n++;
            }
            foreach (var q in model.DanglingEnds)
            {
                var c = new Circle(new Point3d(q.X, q.Y, 0), Vector3d.ZAxis, h * 0.5) { Layer = layer, ColorIndex = 2 };
                Add(tr, ms, c, "INSPECT", "gap"); n++;
            }
            foreach (var q in model.Markers)
            {
                var c = new Circle(new Point3d(q.X, q.Y, 0), Vector3d.ZAxis, h) { Layer = layer, ColorIndex = 1 };
                Add(tr, ms, c, "INSPECT", "marker"); n++;
            }
            return n;
        }

        static void Add(Transaction tr, BlockTableRecord ms, Entity e, string kind, string tag)
        {
            ms.AppendEntity(e);
            tr.AddNewlyCreatedDBObject(e, true);
            e.XData = new ResultBuffer(
                new TypedValue((int)DxfCode.ExtendedDataRegAppName, App),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, kind),
                new TypedValue((int)DxfCode.ExtendedDataAsciiString, tag));
        }

        // Erase only entities carrying our XData of the given kind whose extents center lies in the scope.
        internal static int EraseOwn(Transaction tr, Database db, V2 mn, V2 mx, string kind)
        {
            int n = 0;
            var ms = (BlockTableRecord)tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForRead);
            foreach (ObjectId id in ms)
            {
                var e = tr.GetObject(id, OpenMode.ForRead) as Entity;
                if (e == null) continue;
                using (var rb = e.GetXDataForApplication(App))
                {
                    if (rb == null) continue;
                    var vals = rb.AsArray();
                    if (vals.Length < 2 || !(vals[1].Value is string k) || k != kind) continue;
                }
                var ext = e.Bounds;
                if (ext.HasValue)
                {
                    double cx = (ext.Value.MinPoint.X + ext.Value.MaxPoint.X) / 2, cy = (ext.Value.MinPoint.Y + ext.Value.MaxPoint.Y) / 2;
                    if (cx < mn.X || cx > mx.X || cy < mn.Y || cy > mx.Y) continue;
                }
                e.UpgradeOpen();
                e.Erase();
                n++;
            }
            return n;
        }

        // ---------------------------------------------------------------- extraction

        // The grown box replaces the saved one, so CRANKCLEAR and a repeat generate still find everything drawn.
        static void GrowSavedScope(Document doc, CrankSettings s, double upi, string unitNote, ref V2 mn, ref V2 mx)
        {
            var db = doc.Database;
            V2 pickedMn = mn, pickedMx = mx;
            bool grew = false;
            for (int pass = 0; pass < 8; pass++)
            {
                var im = Extract(db, s, mn, mx, upi, unitNote);
                if (!Pipeline.GrowScope(im, pickedMn, pickedMx, s, im.UnitsPerInch, ref mn, ref mx)) break;
                grew = true;
            }
            if (!grew) return;
            using (doc.LockDocument())
            using (var tr = db.TransactionManager.StartTransaction())
            {
                var store = Store(tr, db, true);
                WriteXrec(tr, store, "SCOPE", new ResultBuffer(
                    new TypedValue((int)DxfCode.XCoordinate, new Point3d(mn.X, mn.Y, 0)),
                    new TypedValue((int)DxfCode.XCoordinate, new Point3d(mx.X, mx.Y, 0))));
                tr.Commit();
            }
            doc.Editor.WriteMessage($"\nScope extended to take in the whole structure it touched: ({mn.X:0.##},{mn.Y:0.##}) - ({mx.X:0.##},{mx.Y:0.##}).");
        }

        static InputModel Extract(Database db, CrankSettings s, V2 mn, V2 mx, double upi, string unitNote)
        {
            var im = new InputModel();
            im.UnitsPerInch = upi;
            im.ScopeMin = mn; im.ScopeMax = mx;
            im.ExtractNotes.Add(unitNote);

            var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            Role? RoleOf(string layer, string blockName)
            {
                if (s.IgnoreHiddenLayers && hidden.Contains(layer)) return null;
                return LayerRoles.Resolve(layer, blockName, s);
            }
            var ownLayers = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { s.CrankLayer, s.InspectLayer, s.ConcealedBeamLayer };

            var unsupported = new Dictionary<string, int>();
            int arcs = 0;
            using (var tr = db.TransactionManager.StartTransaction())
            {
                var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
                foreach (ObjectId lid in lt)
                {
                    var rec = (LayerTableRecord)tr.GetObject(lid, OpenMode.ForRead);
                    if (rec.IsOff || rec.IsFrozen) hidden.Add(rec.Name);
                }
                var ms = (BlockTableRecord)tr.GetObject(SymbolUtilityServices.GetBlockModelSpaceId(db), OpenMode.ForRead);
                var refLayers = new HashSet<string>(s.ReferenceLayers ?? new string[0], StringComparer.OrdinalIgnoreCase);
                var refLabelLayers = new HashSet<string>(s.ReferenceLabelLayers ?? new string[0], StringComparer.OrdinalIgnoreCase);
                Walk(tr, ms, Matrix3d.Identity, null, null, 0, im, RoleOf, ownLayers, hidden, refLayers, refLabelLayers, mn, mx, unsupported, ref arcs);

                var store = Store(tr, db, false);
                if (store != null && store.Contains("DECISIONS"))
                {
                    var x = (Xrecord)tr.GetObject(store.GetAt("DECISIONS"), OpenMode.ForRead);
                    if (x.Data != null)
                    {
                        var vals = x.Data.AsArray();
                        for (int i = 0; i + 1 < vals.Length; i += 2)
                        {
                            var pt = (Point3d)vals[i + 1].Value;
                            (Convert.ToInt16(vals[i].Value) == 1 ? im.VoidPoints : im.SlabPoints).Add(new V2(pt.X, pt.Y));
                        }
                    }
                }
                tr.Commit();
            }
            if (arcs > 0) im.ExtractNotes.Add($"{arcs} curved entit(ies)/segment(s) on structural layers were approximated by chords.");
            if (hidden.Count > 0 && s.IgnoreHiddenLayers) im.ExtractNotes.Add($"Ignored frozen/off layers: {string.Join(", ", hidden.Take(20))}.");
            im.ExtractNotes.Add("Curves per layer in the whole model space, not only the scope: " + string.Join(", ", im.LayerCounts.OrderByDescending(kv => kv.Value).Take(25).Select(kv => $"{kv.Key} ({kv.Value})")));
            foreach (var kv in unsupported) im.ExtractNotes.Add($"UNSUPPORTED on structural layers: {kv.Value} x {kv.Key} (ignored).");
            if (im.VoidPoints.Count + im.SlabPoints.Count > 0)
                im.ExtractNotes.Add($"Stored user decisions: {im.VoidPoints.Count} void, {im.SlabPoints.Count} slab override.");
            return im;
        }

        static void Walk(Transaction tr, BlockTableRecord btr, Matrix3d xf, string parentLayer, string blockName, int depth, InputModel im,
                         Func<string, string, Role?> roleOf, HashSet<string> ownLayers, HashSet<string> hidden, HashSet<string> refLayers, HashSet<string> refLabelLayers, V2 mn, V2 mx, Dictionary<string, int> unsupported, ref int arcs)
        {
            foreach (ObjectId id in btr)
            {
                var ent = tr.GetObject(id, OpenMode.ForRead) as Entity;
                if (ent == null || !ent.Visible) continue;
                string layer = (ent.Layer == "0" && parentLayer != null) ? parentLayer : ent.Layer;

                if (ent is BlockReference br)
                {
                    if (depth > 10) continue;
                    var def = (BlockTableRecord)tr.GetObject(br.BlockTableRecord, OpenMode.ForRead);
                    var named = br.IsDynamicBlock ? (BlockTableRecord)tr.GetObject(br.DynamicBlockTableRecord, OpenMode.ForRead) : def;
                    Walk(tr, def, xf * br.BlockTransform, layer, named.Name, depth + 1, im, roleOf, ownLayers, hidden, refLayers, refLabelLayers, mn, mx, unsupported, ref arcs);
                    continue;
                }
                if (ent is AttributeDefinition) continue;
                if ((ent is DBText || ent is MText) && ownLayers.Contains(layer)) continue;   // never read our own labels
                if (ent is DBText dt)
                {
                    var p = dt.Position.TransformBy(xf);
                    if (p.X >= mn.X && p.X <= mx.X && p.Y >= mn.Y && p.Y <= mx.Y) im.Texts.Add(new InText { P = new V2(p.X, p.Y), S = dt.TextString ?? "" });
                    continue;
                }
                if (ent is MText mt)
                {
                    var p = mt.Location.TransformBy(xf);
                    if (refLabelLayers.Contains(layer)) im.RefTexts.Add((new V2(p.X, p.Y), mt.Contents ?? ""));
                    if (p.X >= mn.X && p.X <= mx.X && p.Y >= mn.Y && p.Y <= mx.Y) im.Texts.Add(new InText { P = new V2(p.X, p.Y), S = mt.Contents ?? "" });
                    continue;
                }

                if (ent is Curve)
                {
                    im.LayerCounts.TryGetValue(layer, out int lc); im.LayerCounts[layer] = lc + 1;
                }
                Role? role = roleOf(layer, blockName);
                if (ent is Dimension refDim && refLabelLayers.Contains(layer))
                {
                    if (refDim is RotatedDimension rd)
                    {
                        Point3d da = rd.XLine1Point.TransformBy(xf), db2 = rd.XLine2Point.TransformBy(xf);
                        im.RefDims.Add((new V2(da.X, da.Y), new V2(db2.X, db2.Y), rd.Rotation * 180 / Math.PI, rd.DimensionText ?? ""));
                    }
                    else if (refDim is AlignedDimension ad)
                    {
                        Point3d da = ad.XLine1Point.TransformBy(xf), db2 = ad.XLine2Point.TransformBy(xf);
                        im.RefDims.Add((new V2(da.X, da.Y), new V2(db2.X, db2.Y), 0, ad.DimensionText ?? ""));
                    }
                }
                if (ent is Curve refCv && refLayers.Contains(layer) && !refCv.Closed)
                {
                    var rp = CurvePoints(tr, refCv, ref arcs);
                    if (rp != null && rp.Count >= 2) im.RefCurves.Add(rp.Select(q => q.TransformBy(xf)).Select(q => new V2(q.X, q.Y)).ToList());
                }
                if (role == null)
                {
                    // Possible opening cross on a layer without a role; the pipeline decides.
                    if (ent is Line loose && !ownLayers.Contains(layer) && !hidden.Contains(layer))
                    {
                        Point3d la = loose.StartPoint.TransformBy(xf), lb = loose.EndPoint.TransformBy(xf);
                        V2 a2 = new V2(la.X, la.Y), b2 = new V2(lb.X, lb.Y);
                        if (G.SegTouchesRect(a2, b2, mn, mx)) im.LooseLines.Add((a2, b2));
                    }
                    continue;
                }
                string src = ent.Handle.ToString();

                if (ent is Hatch || ent is Dimension) continue; // annotation on a structural layer: not geometry
                if (!(ent is Curve cv)) { string k = ent.GetType().Name; unsupported.TryGetValue(k, out int c); unsupported[k] = c + 1; continue; }

                List<Point3d> pts = CurvePoints(tr, cv, ref arcs);
                if (pts == null || pts.Count < 2) { string k = ent.GetType().Name; unsupported.TryGetValue(k, out int c); unsupported[k] = c + 1; continue; }
                bool closed = cv.Closed || pts[0].DistanceTo(pts[pts.Count - 1]) < 1e-9;
                var loop = pts.Select(q => q.TransformBy(xf)).Select(q => new V2(q.X, q.Y)).ToList();
                if (closed && loop.Count > 1 && loop[0].Dist(loop[loop.Count - 1]) < 1e-9) loop.RemoveAt(loop.Count - 1);
                // Closed outlines (columns, openings) are kept when their centroid is in the scope, so a vertex
                // lying exactly on a snapped scope corner is not lost to floating-point noise.
                V2 cen = loop.Count >= 3 ? G.Centroid(loop) : loop[0];
                double tolS = 1e-6 * Math.Max(1.0, Math.Max(Math.Abs(mx.X), Math.Abs(mx.Y)));
                bool inScope = cen.X >= mn.X - tolS && cen.X <= mx.X + tolS && cen.Y >= mn.Y - tolS && cen.Y <= mx.Y + tolS;

                if (role == Role.Column && closed && loop.Count >= 3)
                { if (inScope) im.Columns.Add(loop); continue; }
                if (role == Role.Opening && closed && loop.Count >= 3)
                { if (inScope) im.OpeningPoints.Add(G.Centroid(loop)); continue; }
                int n = closed ? loop.Count : loop.Count - 1;
                for (int i = 0; i < n; i++)
                {
                    V2 a = loop[i], b = loop[(i + 1) % loop.Count];
                    if (G.SegTouchesRect(a, b, mn, mx)) im.Segs.Add(new InSeg(a, b, role.Value, src));
                }
            }
        }

        // Points along any curve in WCS: exact vertices for straight segments, chords for curved ones.
        static List<Point3d> CurvePoints(Transaction tr, Curve cv, ref int curved)
        {
            switch (cv)
            {
                case Line ln:
                    return new List<Point3d> { ln.StartPoint, ln.EndPoint };
                case Polyline pl:
                {
                    var pts = new List<Point3d>();
                    int segs = pl.Closed ? pl.NumberOfVertices : pl.NumberOfVertices - 1;
                    for (int i = 0; i < segs; i++)
                    {
                        if (pl.GetSegmentType(i) == SegmentType.Arc)
                        {
                            curved++;
                            var sp = pl.GetArcSegmentAt(i).GetSamplePoints(9);
                            for (int k = 0; k + 1 < sp.Length; k++) pts.Add(sp[k].Point);
                        }
                        else pts.Add(pl.GetPoint3dAt(i));
                    }
                    if (!pl.Closed && pl.NumberOfVertices > 0) pts.Add(pl.GetPoint3dAt(pl.NumberOfVertices - 1));
                    return pts;
                }
                case Polyline2d _:
                case Polyline3d _:
                {
                    // Parameters run vertex to vertex; subdivide only where the segment is curved.
                    var pts = new List<Point3d>();
                    int last = (int)Math.Round(cv.EndParam);
                    for (int i = 0; i < last; i++)
                    {
                        Point3d a = cv.GetPointAtParameter(i), b = cv.GetPointAtParameter(i + 1), mid = cv.GetPointAtParameter(i + 0.5);
                        pts.Add(a);
                        if (mid.DistanceTo(new Point3d((a.X + b.X) / 2, (a.Y + b.Y) / 2, (a.Z + b.Z) / 2)) > 1e-6)
                        {
                            curved++;
                            for (int k = 1; k < 8; k++) pts.Add(cv.GetPointAtParameter(i + k / 8.0));
                        }
                    }
                    pts.Add(cv.GetPointAtParameter(last));
                    return pts;
                }
                default:
                {
                    // Arc, Circle, Ellipse, Spline: uniform parameter sampling.
                    curved++;
                    var pts = new List<Point3d>();
                    double p0 = cv.StartParam, p1 = cv.EndParam;
                    int nSeg = 32;
                    for (int k = 0; k <= nSeg; k++) pts.Add(cv.GetPointAtParameter(p0 + (p1 - p0) * k / nSeg));
                    return pts;
                }
            }
        }

        // Units from settings or INSUNITS; otherwise the scale confirmed for this drawing (stored in the
        // drawing), otherwise ask once. Display settings (LUNITS) are never used to assume a scale.
        static bool GetUnits(Document doc, CrankSettings s, out double upi, out string note)
        {
            var db = doc.Database;
            double? confirmed = null;
            using (var tr = db.TransactionManager.StartTransaction())
            {
                var store = Store(tr, db, false);
                if (store != null && store.Contains("UNITS"))
                {
                    var v = ((Xrecord)tr.GetObject(store.GetAt("UNITS"), OpenMode.ForRead)).Data?.AsArray();
                    if (v != null && v.Length > 0) confirmed = Convert.ToDouble(v[0].Value);
                }
                tr.Commit();
            }
            if (UnitRules.Resolve((int)db.Insunits, db.Lunits, s.UnitsPerInch, confirmed, out upi, out note) == UnitStatus.Resolved) return true;
            doc.Editor.WriteMessage("\n" + note);
            if (!AskUnits(doc, out upi)) return false;
            note = $"Units: INSUNITS not set; user confirmed {upi} drawing units per inch for this drawing.";
            return true;
        }

        static bool AskUnits(Document doc, out double upi)
        {
            upi = 0;
            var ed = doc.Editor; var db = doc.Database;
            var ko = new PromptKeywordOptions("\nWhat is 1 drawing unit?");
            foreach (var c in UnitRules.Choices) ko.Keywords.Add(c.Keyword);
            ko.AllowNone = false;
            var kr = ed.GetKeywords(ko);
            if (kr.Status != PromptStatus.OK) return false;
            upi = UnitRules.Choices.First(c => c.Keyword == kr.StringResult).UnitsPerInch;
            using (doc.LockDocument())
            using (var tr = db.TransactionManager.StartTransaction())
            {
                WriteXrec(tr, Store(tr, db, true), "UNITS", new ResultBuffer(new TypedValue((int)DxfCode.Real, upi)));
                tr.Commit();
            }
            return true;
        }

        // ---------------------------------------------------------------- storage, layers, settings, report

        static DBDictionary Store(Transaction tr, Database db, bool create)
        {
            var nod = (DBDictionary)tr.GetObject(db.NamedObjectsDictionaryId, OpenMode.ForRead);
            if (nod.Contains(App)) return (DBDictionary)tr.GetObject(nod.GetAt(App), OpenMode.ForRead);
            if (!create) return null;
            nod.UpgradeOpen();
            var d = new DBDictionary();
            nod.SetAt(App, d);
            tr.AddNewlyCreatedDBObject(d, true);
            return d;
        }

        static void WriteXrec(Transaction tr, DBDictionary d, string key, ResultBuffer rb)
        {
            if (d.Contains(key))
            {
                var x = (Xrecord)tr.GetObject(d.GetAt(key), OpenMode.ForWrite);
                x.Data = rb;
            }
            else
            {
                if (!d.IsWriteEnabled) d.UpgradeOpen();
                var x = new Xrecord { Data = rb };
                d.SetAt(key, x);
                tr.AddNewlyCreatedDBObject(x, true);
            }
        }

        static bool TryGetScope(Database db, out V2 mn, out V2 mx)
        {
            mn = mx = new V2(0, 0);
            using (var tr = db.TransactionManager.StartTransaction())
            {
                var store = Store(tr, db, false);
                if (store == null || !store.Contains("SCOPE")) return false;
                var x = (Xrecord)tr.GetObject(store.GetAt("SCOPE"), OpenMode.ForRead);
                var v = x.Data?.AsArray();
                if (v == null || v.Length < 2) return false;
                var a = (Point3d)v[0].Value; var b = (Point3d)v[1].Value;
                mn = new V2(a.X, a.Y); mx = new V2(b.X, b.Y);
                tr.Commit();
                return true;
            }
        }

        static void EnsureRegApp(Transaction tr, Database db)
        {
            var rat = (RegAppTable)tr.GetObject(db.RegAppTableId, OpenMode.ForRead);
            if (rat.Has(App)) return;
            rat.UpgradeOpen();
            var r = new RegAppTableRecord { Name = App };
            rat.Add(r);
            tr.AddNewlyCreatedDBObject(r, true);
        }

        static bool EnsureLayer(Transaction tr, Database db, string name, short color, out string error)
        {
            error = null;
            var lt = (LayerTable)tr.GetObject(db.LayerTableId, OpenMode.ForRead);
            if (lt.Has(name))
            {
                var rec = (LayerTableRecord)tr.GetObject(lt[name], OpenMode.ForRead);
                if (rec.IsLocked || rec.IsFrozen) { error = $"Layer {name} is locked or frozen; unlock/thaw it and retry."; return false; }
                return true;
            }
            lt.UpgradeOpen();
            var ltr = new LayerTableRecord { Name = name, Color = Color.FromColorIndex(ColorMethod.ByAci, color) };
            lt.Add(ltr);
            tr.AddNewlyCreatedDBObject(ltr, true);
            return true;
        }

        static CrankSettings LoadSettings(Editor ed, StringBuilder report = null)
        {
            string path = Path.Combine(BaseFolder, "settings.json");
            var opts = new JsonSerializerOptions { ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, PropertyNameCaseInsensitive = true, WriteIndented = true };
            try
            {
                if (!File.Exists(path))
                {
                    Directory.CreateDirectory(BaseFolder);
                    File.WriteAllText(path, JsonSerializer.Serialize(CrankSettings.Standard(), opts));
                    ed.WriteMessage($"\nCreated standard settings: {path}");
                    report?.AppendLine("Settings: standard written to " + path);
                    return CrankSettings.Standard();
                }
                string json = File.ReadAllText(path);
                var s = JsonSerializer.Deserialize<CrankSettings>(json, opts) ?? new CrankSettings();
                report?.AppendLine("Settings: loaded " + path);
                // The file overrides source defaults, and keys from older versions are silently ignored: report both.
                using (var parsed = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }))
                {
                    var known = new HashSet<string>(typeof(CrankSettings).GetProperties().Select(p => p.Name), StringComparer.OrdinalIgnoreCase);
                    var unknown = parsed.RootElement.EnumerateObject().Select(p => p.Name).Where(n => !known.Contains(n)).ToList();
                    if (unknown.Count > 0)
                    {
                        ed.WriteMessage($"\nWARNING: settings.json has {unknown.Count} key(s) this version ignores. See the report.");
                        report?.AppendLine("Settings: IGNORED unknown keys: " + string.Join(", ", unknown));
                    }
                }
                report?.AppendLine("Settings: effective " + JsonSerializer.Serialize(s));
                return s;
            }
            catch (System.Exception ex)
            {
                ed.WriteMessage($"\nWARNING: settings.json could not be read ({ex.Message}). Using built-in defaults; the file was not modified.");
                report?.AppendLine("Settings: INVALID, defaults used: " + ex.Message);
                return new CrankSettings();
            }
        }

        static string SaveReport(CrankSettings s, string cmd, StringBuilder sb)
        {
            // A report must never stop the drawing: if Documents is blocked (e.g. Windows ransomware protection
            // or a OneDrive folder), the report goes to the temp folder instead, and if that fails too it is skipped.
            string name = $"{cmd}_{DateTime.Now:yyyyMMdd_HHmmss}.txt";
            string preferred = string.IsNullOrWhiteSpace(s.ReportFolder) ? Path.Combine(BaseFolder, "reports") : s.ReportFolder;
            foreach (string dir in new[] { preferred, Path.Combine(Path.GetTempPath(), "SlabCrank2027") })
            {
                try
                {
                    Directory.CreateDirectory(dir);
                    string path = Path.Combine(dir, name);
                    File.WriteAllText(path, sb.ToString());
                    return path;
                }
                catch (System.Exception) { }
            }
            return "(report could not be saved)";
        }

        static void WriteReport(StringBuilder r, string cmd, Model m, CrankSettings s, double u, V2 mn, V2 mx)
        {
            var ic = CultureInfo.InvariantCulture;
            r.AppendLine($"{BuildTag}  {cmd}  {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
            r.AppendLine($"Scope: {mn} - {mx}");
            r.AppendLine($"Conventions: L = {s.SpanConvention} span; skip < {s.MinSpanIn} in (per direction); cranks: jog {s.JogOffsetIn} in over {s.BendRunIn} in, jog {s.BendAnchor} at L/4 from each support face.");
            r.AppendLine("Symbols are schematic plan representations; they do not define bar size, spacing, bend geometry or anchorage.");
            r.AppendLine();
            r.AppendLine("DIAGNOSTICS");
            foreach (var d in m.Diag) r.AppendLine("  " + d);
            r.AppendLine();
            r.AppendLine("PANELS (dimensions in inches)");
            foreach (var p in m.Panels)
            {
                var f = p.Face;
                r.AppendLine(string.Format(ic, "{0} {1} centroid {2} bbox {3:0.##} x {4:0.##} fill {5:0.00} {6}",
                    p.Id, f.Cls, f.Centroid, f.LongSide / u, f.ShortSide / u, f.Fill, f.Cls == FaceClass.Opening ? "(" + f.Reason + ")" : ""));
                foreach (var n in p.Notes) r.AppendLine("     note: " + n);
                foreach (var sp in p.Spans)
                {
                    r.AppendLine(string.Format(ic, "   {0}: L={1:0.###} type {2} ends {3}({4:0.##}) / {5}({6:0.##}) beyond {7} / {8} shift {9:0.##} -> {10}",
                        sp.Dir, sp.L / u, sp.Type, sp.Support1, sp.W1 / u, sp.Support2, sp.W2 / u, sp.Beyond1, sp.Beyond2, sp.Shift / u,
                        sp.Eligible ? sp.Reason : "SKIP: " + sp.Reason));
                    if (sp.Type == SpanType.Crank && sp.Eligible)
                        r.AppendLine(string.Format(ic, "        L/4={0:0.###}; bar A jog {1:0.###}..{2:0.###} from face 1; bar B jog {3:0.###}..{4:0.###} from face 2",
                            sp.Quarter / u, sp.BendStartA / u, sp.BendEndA / u, sp.BendStartB / u, sp.BendEndB / u));
                    foreach (var b in sp.Bars)
                        r.AppendLine("        " + b.Kind + " " + string.Join(" ", b.Pts.Select(q => q.ToString())));
                }
            }
        }
    }
}
