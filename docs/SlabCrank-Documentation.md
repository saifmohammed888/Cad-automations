# SlabCrank: Technical Documentation

SlabCrank is an AutoCAD 2027 plug-in (C#, .NET 10, Windows x64) that reads a structural framing plan, finds the slab panels between beams, walls and columns, and draws **schematic crank bar symbols** (cranked and straight reinforcement lines) with optional dimensions and labels.

Build tag: `SlabCrank 1.9.2 (single-file, AutoCAD 2027 / net10.0-windows)`

> **Important:** The drawn symbols are plan representations only. Bar size, spacing, bend height, radius, anchorage and structural adequacy are **not** computed. Engineering values come only from the user's settings rules.

---

## Contents

1. [Repository layout](#1-repository-layout)
2. [Build and install](#2-build-and-install)
3. [Commands](#3-commands)
4. [Typical workflow](#4-typical-workflow)
5. [Settings reference](#5-settings-reference)
6. [Architecture](#6-architecture)
7. [Data model](#7-data-model)
8. [Processing pipeline](#8-processing-pipeline)
9. [Function reference](#9-function-reference)
10. [Output, storage and reports](#10-output-storage-and-reports)
11. [Self-tests](#11-self-tests)
12. [Known limitations and developer notes](#12-known-limitations-and-developer-notes)

---

## 1. Repository layout

| File | Purpose |
|---|---|
| `SlabCrank.cs` | The entire plug-in (~4,000 lines). Contains the pure geometry core (`SlabCrank.Core`) and the AutoCAD command layer (`SlabCrank`). |
| `CADAutomation.csproj` | SDK-style project. Targets `net10.0-windows`, x64, assembly name `CADAutomation`. References AutoCAD's `AcCoreMgd`, `AcDbMgd` and `AcMgd` from `$(AcadDir)` (default `C:\Program Files\Autodesk\AutoCAD 2027`) with `Private=false`, so they are never copied. |
| `settings.json` | The agreed-standard settings file. Loaded from `Documents\SlabCrank2027\settings.json` at run time (see [§10](#10-output-storage-and-reports)). |
| `.gitignore` | Ignores `bin/`, `obj/`, `*.dll`, `*.pdb`, `*.dwg`, `*.bak`, `*.zip`, and `autodesk_backup_code.txt`. |
| `docs/SlabCrank-Documentation.md` | This document. |

The project compiles `SlabCrank.cs` only (`EnableDefaultCompileItems=false`). Nullable is disabled and implicit usings are off.

---

## 2. Build and install

These steps need **Windows** and **AutoCAD 2027**. The plug-in cannot be compiled or loaded on macOS.

```bash
dotnet build -c Release
# If AutoCAD is not in the default folder:
dotnet build -c Release -p:AcadDir="D:\Autodesk\AutoCAD 2027"
```

1. In AutoCAD, run `NETLOAD` and select `bin\Release\CADAutomation.dll`.
2. Confirm the build: `CRANKVERSION` prints the build tag, DLL path, timestamp and SHA-256.
3. Run `CRANKSELFTEST` to run the 155 built-in geometry checks ([§11](#11-self-tests)).

The plug-in reads its settings from `Documents\SlabCrank2027\settings.json`. Copy the repo's `settings.json` there so the agreed standard is used. If the file is missing, the plug-in writes `CrankSettings.Standard()` to that path on first run. Standard() and the repo file should match, but the repo file is what users edit (see [§12](#12-known-limitations-and-developer-notes)).

---

## 3. Commands

| Command | Handler | What it does | Changes the drawing? |
|---|---|---|---|
| `CRANKVERSION` | `Commands.CrankVersion` | Prints the build tag, loaded DLL path, timestamp and SHA-256. | No |
| `CRANKSELFTEST` | `Commands.CrankSelfTest` | Runs `SelfTest.RunAll()` and prints PASS/FAIL lines. | No |
| `CRANKSCOPE` | `Commands.CrankScope` | Asks for two corners of a rectangle around the structure, with object snap off. Saves the box in the drawing. | Stores an XRecord only |
| `CRANKINSPECT` | `Commands.CrankInspect` → `Execute(draw:false)` | Analyses the scope. Draws panel outlines, IDs, centre lines, rejected lines, gaps, markers and annotations on `SLABCRANK-INSPECT`. Writes a report. | Yes, on the inspect layer only |
| `CRANKGENERATE` | `Commands.CrankGenerate` → `Execute(draw:true)` | Analyses the scope and draws crank/straight bars, dimensions and labels on `SLABCRANK-GENERATED`. Replaces the previous output. | Yes |
| `CRANKVOID` | `Commands.CrankVoid` | Asks for a point inside a cell and a keyword: **Void**, **Slab** or **Clear**. Stores the decision for the drawing. Use it to settle small enclosed cells (lifts, stairs, shafts). | Stores an XRecord only |
| `CRANKUNITS` | `Commands.CrankUnits` | Asks what one drawing unit is (Inch, Foot, Millimeter, Centimeter, Meter) and stores it. Used only when INSUNITS is not set. | Stores an XRecord only |
| `CRANKCLEAR` | `Commands.CrankClear` | Erases only SlabCrank `CRANK` and `INSPECT` entities whose centre lies inside the saved scope. Other entities are not touched. | Yes, own entities only |

### Command messages to expect

- `No scope saved. Run CRANKSCOPE first.`
- `Units not confirmed; the drawing was not changed.`
- `No beam, column or wall geometry matched the layer patterns`, with a list of layers in model space. Fix this in `settings.json`.
- `SCOPE: … open line end(s) lie on the scope boundary`. The scope cuts the structure, so enlarge it.
- `REVIEW: unconfirmed small enclosed cell`. Run `CRANKVOID` on the cell.

---

## 4. Typical workflow

1. **`CRANKSCOPE`**: window around the whole structural plan. Include the full plan so the structure is not cut.
2. **`CRANKUNITS`** (only if `INSUNITS` is unset and `UnitsPerInch` is not in settings).
3. **`CRANKINSPECT`**: check panel detection, the `REVIEW` and `AUTO-CONFIRMED` tags, `REJECTED` lines, `GAP` ends and `UNRESOLVED` regions. Read the report.
4. **`CRANKVOID`** on any `REVIEW` cell: choose **Void** (lift, stair, shaft) or **Slab**.
5. Repeat step 3 until the inspection is clean.
6. **`CRANKGENERATE`**: draw the bars. Re-running it replaces the previous output.
7. **`CRANKCLEAR`** if the output must be removed.

---

## 5. Settings reference

`CrankSettings` is a plain class serialised with `System.Text.Json`. Property names are case-insensitive. Unknown keys in the file are ignored, and the report lists them. All lengths are in **inches** and are multiplied by the drawing's units-per-inch (`u`) at run time. A few values are noted as "samples" in the source, meaning they were measured from reinforcement samples.

Values below are the **file** values in `settings.json`. The class defaults differ in several places (for example `BendAnchor` defaults to `Middle` in code and `End` in the file), and the file wins.

### 5.1 Layers and extraction

| Key | File value | Meaning |
|---|---|---|
| `BeamLayers` | `*BEAM*`, `*BM`, `CNB*`, `*CONCEAL*` | Layer patterns for beams. `*`/`?` wildcards, case-insensitive. First matching role wins. |
| `ColumnLayers` | `COL*`, `*-COL*`, `*_COL*`, `*COLUMN*` | Column layers. |
| `WallLayers` | `*WALL*` | Wall layers. |
| `SlabEdgeLayers` | `*SLAB*EDGE*`, `*EDGE*SLAB*`, `*SLABEDGE*` | Slab edge layers. Read with the structure but not used as supports. |
| `OpeningLayers` | `*OPENING*`, `*VOID*`, `*SHAFT*`, `*CUTOUT*`, `*CUT-OUT*` | Opening outlines. Closed outlines here become opening markers. |
| `ColumnBlockNames` | `*COL*`, `*COLUMN*` | Block names treated as columns when the entity's layer has no role. |
| `IgnoreHiddenLayers` | `true` | Skip entities on frozen or off layers. |
| `UnitsPerInch` | `null` | Drawing units per inch. `null` = use INSUNITS or the `CRANKUNITS` value. |
| `ReferenceLayers` | `REINF` | Layers holding a completed reference area, used when `LearnFromReference` is on. |
| `ReferenceLabelLayers` | `REINF`, `DIM` | Layers holding reference text and dimensions. |

### 5.2 Beam representation and geometry tolerances

| Key | File value | Meaning |
|---|---|---|
| `BeamRepresentation` | `Auto` | `Auto`, `Faces` (two lines per beam) or `Centerlines`. |
| `CenterlineBeamWidthIn` | `0` | Width used to convert centre lines to faces. `0` = never guessed; the run stops with a message. |
| `KeepWallOnlyStructures` | `true` | Wall groups with paired faces count as supports. |
| `SnapToleranceIn` | `0.05` | Snapping and coincidence tolerance. |
| `MinSpanIn` | `8` | Spans shorter than this are skipped (per direction). |
| `MinBeamWidthIn` / `MaxBeamWidthIn` | `3` / `18` | Range of beam widths used to pair parallel faces and to find supports. |
| `BridgeBeamGapsUpToIn` | `10` | Joins a short gap between two free ends of one beam line. `0` = report only. |
| `ScopeGrowMaxIn` | `72` | How far a scope may grow to take in structure it cuts. |
| `EdgeStripMaxDepthIn` | `36` | Shallow strips up to this depth may carry bars to the building edge. |

### 5.3 Crank geometry

| Key | File value | Meaning |
|---|---|---|
| `SpanConvention` | `Clear` | `Clear` = L is face to face. `Centerline` = L measured centre to centre. |
| `JogOffsetIn` | `3.27` | Lateral offset of the jog. |
| `BendRunIn` | `2.31` | Length over which the jog runs. |
| `BendAnchor` | `End` | `Start`, `Middle` or `End`: which part of the jog sits at L/4. |
| `JogSense` | `1` | Sign of the jog direction (`+1` matches the reference). |
| `JogPattern` | `Mirrored` | `Mirrored` (sample 3) or `Parallel` (sample 2). |
| `JogFlipWhenOtherSpanOverIn` | `0` | Mirrored jogs reverse in a direction whose perpendicular span exceeds this. `0` = off. |
| `CrankedBarSpacingIn` | `6` | Distance between the two cranked bars. |
| `ParallelExtraOffset1In` / `2In` | `4.77` / `0.13` | Extra-bar offsets used with `Parallel` jogs. |
| `BendStationTable` | `[]` (class) | Drafted bend stations `[largest L/4, station]`. Empty = exact L/4. Filled by `StyleLearner`. |
| `BendRoundToIn` | `0` | Rounds L/4 to a multiple of this. Wins over the table. `0` = off. |

### 5.4 Extra bars, continuity and straight bars

| Key | File value | Meaning |
|---|---|---|
| `AddExtraBarsAtDiscontinuousEnds` | `true` | Add an extra bar at each end with nothing beyond the support. |
| `ExtraBarOffsetIn` | `5.08` | Offset of an extra bar beyond the arriving cranked bar. |
| `ExtraBarsAt` | `DiscontinuousEnds` | `DiscontinuousEnds`, `EndsWithoutContinuity` or `ExteriorAndOpenings`. |
| `ExtraBarsSolid` | `true` | Extra bars stay continuous, whatever the cranks use. |
| `SecondBarLinetype` | `HIDDEN` | Linetype for bar B, the extras, and the dashed part of a crank. Empty = by layer. |
| `SecondBarLinetypeScale` | `5` | Linetype scale. |
| `ContinuityAtSupports` | `false` | A bar starting at a shared support begins at the neighbour's L/4. |
| `ContinuityMinSpanIn` | `108` | Both spans must be at least this long for continuity. |
| `StraightBarsMaxSpanIn` | `0` | Spans up to this get straight bars. |
| `StraightBarsBelowSpanIn` | `100` | Spans under this get straight bars. |
| `StraightBarsMaxLongSideIn` / `ShortSideIn` | `128` / `54` | Panels up to this size get straight bars. |
| `StraightShortSpanWhenLongOverShort` | `2.2` | One-way panels: short span straight when long/short exceeds this. |
| `StraightBarsAcrossNeighbours` | `true` | Straight bars of neighbouring panels in a row become one pair. |
| `StraightBarsStripMinIn` | `30` | A strip this shallow keeps its own straight bars. |
| `InteriorStripsStraight` | `true` | Narrow strips with slab beyond both ends get straight bars at any length. |
| `OneLabelPerStraightRow` | `false` | Along a shared pair, only the longest panels keep their label. |
| `CrankThroughNeighbourBelowIn` | `50` | A crank runs on through a shallow neighbour lying across its whole width. |
| `StackedPanelsShareDetail` | `true` | Stacked panels on the same support lines share bend station and extras. |
| `StackedSpanToleranceIn` | `6` | How close two spans on a shared support line must be to count as stacked. |
| `NarrowPanelBetweenBeams` | `true` | A strip wider than the strips along both long sides is slab. |
| `BandToleranceIn` | `1` | Tolerance for "same band" (panels whose extents line up). |
| `EndOverhangToleranceIn` | `0.5` | Allowed overshoot at a bar's very end (for example sloped edges). |
| `MoveBarsToFit` | `true` | If a pair does not fit, try bar lines 1 in apart. |
| `LateralShiftStepIn` | `6` | Step when shifting a bar line sideways to avoid a beam or column. |
| `BarsMayRunThroughColumns` | `true` | Bars may continue past a column on the bar line. |
| `KeepBarsWhenNoClearLine` | `true` | Keep the bars when no clear offset exists, instead of skipping the span. |

### 5.5 Concealed beams

| Key | File value | Meaning |
|---|---|---|
| `ConcealedBeamSpanIn` | `180` | A clear span over this gets a concealed beam at its centre. `0` = off. |
| `ConcealedBeamWidthIn` | `8` | Width of the concealed beam. |
| `ConcealedBeamPosition` | `CenterOrColumn` | `Center`, `AlignToBeam` (line up with a beam framing into the side) or `CenterOrColumn` (on a column near the centre). |
| `ConcealedBeamColumnWithinIn` | `24` | How far a column may be from the span centre under `CenterOrColumn`. |
| `ConcealedBeamDrawOnly` | `true` | Draw the beam but run bars through as if it were not there. |
| `ConcealedBeamBarsRunStraight` | `false` | Bars along a divided span run straight across the beam. |
| `ConcealedBeamLabel` | empty | Text placed on the beam. Empty = none. |
| `ConcealedBeamLayer` | `SLABCRANK-CB` | Layer for the beam outline and hatch. |
| `ConcealedBeamColor` / `HatchColor` | `8` / `8` | Colours. |
| `ConcealedBeamHatch` / `HatchScale` | `ANSI37` / `30` | Hatch pattern and scale. |

### 5.6 Openings and small cells

| Key | File value | Meaning |
|---|---|---|
| `ReviewSmallPanelMaxSpanIn` | `72` | Enclosed cells with a longest span up to this need review. |
| `AutoConfirmSmallCellsWhenOpeningsMarked` | `true` | If the drawing already marks openings, unmarked small cells are treated as slab (with a note). |
| `OpeningLabelWords` | `LIFT`, `STAIR`, `OPENING`, `CUT-OUT`, `CUTOUT`, `VOID`, `SHAFT`, `DUCT` | Text that marks an opening. |
| `OpeningNameLargeMinSideIn` | `70` | Openings with a short side at least this get the large name. |
| `OpeningNameLarge` / `Small` | `STAIRCASE` / `LIFT` | Names for large and small unnamed openings. |

### 5.7 Annotations and labels

| Key | File value | Meaning |
|---|---|---|
| `AddAnnotations` | `true` | Add dimensions, labels and dots with the bars. |
| `DimStyle` | `Rohith` | Dimension style. Falls back to the current style if missing. |
| `StationDimText` / `StationDimText1` | empty | Text for station dimensions (`<>` is the measured value). |
| `StationDimOffset1In` / `2In` | `3.69` / `4.07` | Offsets of station dimensions. |
| `DistributionDimOffsetIn` | `18` | Offset of distribution dimension lines. |
| `DistributionTextFormat` | `{\H0.55556x;<>}` | MText format, `<>` replaced by the label. |
| `LabelAlongX` / `LabelAlongY` | `0.23` / `0.75` | Position of the distribution text along a span. |
| `LabelTextStyle` / `LabelTextHeightIn` / `LabelTextColor` | `ARIALA` / `4.792` / `20` | Panel label text. |
| `DimTextStyle`, `DimColor`, `DimScale`, `DimArrowIn`, `StationDimTextIn` | various | Dimension appearance. |
| `DotRadiusIn` | `0.6` | Radius of the dot where a distribution line crosses a bar. |
| `SkipSizeDimWhenNoRoom` | `true` | Skip the size dimension in strips with no room for the offset. |
| `PanelLabelMinLongSideIn` / `PanelLabelMaxLongSideIn` | `59` / `107` | Panels within this range get a panel label. |
| `BothWaysWord` | `Bothways` | Word for a panel with equal bars both ways. |
| `SpanLabels`, `PanelLabels` | `[]` | Text rules by span or panel size, `{MinIn, MaxIn, Text}`. |
| `BarSizes` | `[]` | Bar diameters by longest clear span, `{MaxLongSpanIn, LongDia, ShortDia}` (mm). |
| `SpanSpacings`, `PanelSpacings` | `[]` | Spacing text rules. |

**Engineering values come only from `BarSizes`, `SpanSpacings`, `PanelSpacings`, `SpanLabels` and `PanelLabels`.** The code never derives them from geometry. A span with no matching rule gets no text, and the diagnostics report it.

### 5.8 Output layers and inspection

| Key | File value | Meaning |
|---|---|---|
| `CrankLayer` | `SLABCRANK-GENERATED` | Layer for generated bars and annotations. |
| `CrankColor` | `3` | Colour of that layer. |
| `InspectLayer` | `SLABCRANK-INSPECT` | Layer for inspection output. |
| `InspectTextHeightIn` | `4` | Inspection text height. |
| `ReportFolder` | empty | Report folder. Empty = `Documents\SlabCrank2027\reports`. |
| `LearnFromReference` | `false` | Learn drafting conventions from a completed reference area (see `StyleLearner`). |

---

## 6. Architecture

The file has two halves:

```
SlabCrank.cs
├── namespace SlabCrank.Core       (no AutoCAD types: testable without AutoCAD)
│   ├── CrankSettings, LabelRule, BarSizeRule   settings
│   ├── V2, InSeg, InText, InputModel           primitives and input
│   ├── Face, Bar, Annot, SpanResult, Panel, Model   geometry and results
│   ├── G                                        geometry helpers
│   ├── Pipeline                                 the analysis (steps 0–8, §8)
│   ├── StyleLearner                             learns conventions from a reference
│   ├── IOutputSink, Generator                   writes output through an interface
│   ├── LayerRoles, UnitRules                    layer→role and unit rules
│   ├── Graph                                    planar graph of the structure
│   └── SelfTest                                 155 geometry checks
└── namespace SlabCrank            (AutoCAD)
    └── Commands                    command handlers, extraction, drawing, storage, reports
```

**Design rules visible in the code**

- The core works in **inches after scaling** (`u` = units per inch). It never assumes a drawing scale.
- The core writes to `IOutputSink`. `AcadSink` writes to AutoCAD. `FakeSink` is used in tests.
- Every AutoCAD write runs in a transaction. A failure aborts it, so **a failed run changes nothing**.
- Every entity SlabCrank draws carries XData (`SLABCRANK`, kind, tag). Only tagged entities are erased.
- Settings are never guessed. Units come from INSUNITS, settings or a confirmed value. Centre-line beam widths need an explicit setting. Bar sizes and spacings come only from user rules.

---

## 7. Data model

| Type | Kind | Key fields | Notes |
|---|---|---|---|
| `V2` | `readonly struct` | `X`, `Y` | 2D point or vector. Operators `+ - * -`. Methods `Dot`, `Cross`, `Len`, `Unit`, `Dist`. |
| `Role` | `enum` | `Beam, Column, Wall, SlabEdge, Opening` | Role of an input line. |
| `InSeg` | class | `A`, `B`, `Role`, `Src` | Structural line segment. `Src` is the source entity handle (for reports). |
| `InText` | class | `P`, `S` | Text inside the scope. |
| `InputModel` | class | `Segs`, `Columns`, `Texts`, `VoidPoints`, `SlabPoints`, `OpeningPoints`, `LooseLines`, `RefCurves`, `RefTexts`, `RefDims`, `LayerCounts`, `UnitsPerInch`, `ScopeMin/Max`, `AvoidBands`, `ExtractNotes` | Everything extracted from the drawing. |
| `FaceClass` | `enum` | `Unclassified, Outer, Sliver, Column, Strip, Slab, Opening, Unresolved` | Classification of a bounded region. `Unclassified` must stay first (default value). |
| `Face` | class | `Poly`, `Area`, `Thick`, `ShortSide`, `LongSide`, `Fill`, `Centroid`, `Ex`, `Ey`, `Cls`, `Reason`, `StripKind`, `Holes` | A bounded region. `Ex`/`Ey` are its dominant axes. `Fill` = area / bounding box area. |
| `SpanType` | `enum` | `Skip, Crank` | Whether a span gets bars. |
| `SpanResult` | class | `Dir`, `Owner`, `Type`, `L`, `Quarter`, `W1`, `W2`, `Support1/2`, `Beyond1/2`, `P1`, `P2`, `O1`, `O2`, `End1`, `End2`, `Edge1/2`, `Band1/2`, `Bars`, `BendStartA/EndA/StartB/EndB`, `StationCap`, `ForceExtra1/2`, `RunPanels`, `Reason` | One span across a panel in one direction (X or Y). `Eligible` = has bars. |
| `Bar` | class | `Kind` (`CRANK`, `STRAIGHT`, `EXTRA`), `Pts`, `Linetype` | A bar polyline. `Parts()` splits a dashed crank so only its start-to-jog part gets the linetype. |
| `Annot` | class | `Kind` (`DIM`, `TEXT`, `DOT`, `CB`, `CBTEXT`), `A`, `B`, `Line`, `Poly`, `Text`, `Tag` | A dimension, text, dot or concealed-beam outline. |
| `Panel` | class | `Id` (`P01`…), `Face`, `RefPoint`, `Spans`, `NeedsReview`, `Confirmed`, `NoPanelLabel`, `Notes` | One slab cell. |
| `Model` | class | `Panels`, `Faces`, `Edges`, `RejectedSegs`, `Markers`, `DanglingEnds`, `Diag`, `Annots`, `CenterLines`, `Fatal`, `EligibleSpans` | Result of one analysis. `Fatal` is set when the drawing cannot be read. |
| `LabelRule` | class | `MinIn`, `MaxIn`, `Text` | Text rule. Matched with a 0.05 in tolerance. |
| `BarSizeRule` | class | `MaxLongSpanIn`, `LongDia`, `ShortDia` | Bar diameter rule (mm). |

---

## 8. Processing pipeline

`Pipeline.Run` wraps `RunOnce`. If concealed beams are enabled, it re-runs `RunOnce` up to five times, adding concealed beams where spans are too long.

| Stage | Where | What happens |
|---|---|---|
| **0. Input** | `RunOnce` | Keeps segments longer than the snap tolerance. Columns add their footprint edges as `Column` segments. Stops with `Fatal` if there is no beam, column or wall. |
| **0b. Beam representation** | `ResolveBeamRepresentation` | Decides whether beams are faces or centre lines. Centre lines become faces only with `CenterlineBeamWidthIn`. |
| **1. Opening markers** | `ExtractMarkers`, `MarkersFromLooseLines` | Finds crosses (two oblique lines crossing near their middles). Also takes closed opening outlines. Crossed lines are removed from the structure. |
| **2. Connectivity** | `FilterConnected`, `BridgeBeamGaps` | Groups touching segments. Keeps groups that touch a beam or column, plus wall-only groups with parallel faces. Everything else is rejected as frame, title or annotation. Optionally bridges short gaps. |
| **3–5. Graph** | `Graph.Build`, `PruneDangling` | Builds a planar graph by splitting segments at every crossing and snapping nodes. Removes dangling edges. Reports free ends as `GAP`. |
| **6. Faces** | `TraceFaces`, `MakeFace`, `AttachHoles` | Walks the planar graph to find bounded faces. Islands (disconnected loops) become holes of their host. |
| **7. Classification** | `Classify`, `PromoteStripsBetweenBeams` | Labels each face: sliver, column, strip (beam/wall), slab, opening or unresolved. Applies cross markers, opening labels and user decisions. |
| **8. Panels, spans, bars** | `BuildPanels` | Numbers panels in rows. For each panel and direction, `PlaceSpan` finds the chord, supports and what lies beyond each end. `Continuations` settles edge strips and bands. `MakeBars` builds the bars. `MergeStraightRows`, `ShareStackedDetail` and `Annotate` finish the layout. |

---

## 9. Function reference

Functions are grouped as they appear in `SlabCrank.cs`. Line numbers are approximate and may move as the file changes.

### 9.1 Settings and primitives (≈ lines 54–420)

| Member | Line | Description |
|---|---|---|
| `CrankSettings` (class) | 54 | All user-tunable values; see [§5](#5-settings-reference). |
| `CrankSettings.Standard()` | 201 | Returns the agreed-standard values. Written to `settings.json` when that file does not exist. |
| `LabelRule`, `BarSizeRule` | 264, 271 | Text and bar-size rule records. |
| `V2` (struct) | 280 | 2D vector with `Dot`, `Cross`, `Len`, `Unit()` (zero-safe), `Dist`, and an invariant-culture `ToString`. |
| `InSeg`, `InText`, `InputModel`, `Face`, `Bar`, `Annot`, `SpanResult`, `Panel`, `Model` | 299–417 | Data model; see [§7](#7-data-model). |
| `Face.Contains(q)` | 340 | True if `q` is inside the outer polygon and not inside any hole. |
| `Bar.Parts()` | 352 | Splits a crank with a linetype into a dashed part (start to jog end) and a solid part. Other bars are returned unchanged. |

### 9.2 Geometry helpers — `G` (≈ lines 421–546)

| Function | Description |
|---|---|
| `Area(p)` | Signed shoelace area of a polygon. |
| `Perimeter(p)` | Closed-polygon perimeter. |
| `Centroid(p)` | Polygon centroid. Falls back to the vertex average for zero-area input. |
| `Inside(q, p)` | Point-in-polygon by ray casting. |
| `SegDist(q, a, b, out t)` | Distance from `q` to segment `ab`, and the clamped parameter `t`. |
| `Intersect(a, b, c, d, out t, out u)` | Line–line intersection parameters. Returns false for parallel lines. |
| `Simplify(poly, tol)` | Removes near-duplicate and near-collinear vertices. |
| `Axes(p, out ex, out ey)` | Dominant orthogonal axes of a polygon. |
| `AxesOfEdges(edges, out ex, out ey)` | Builds a histogram of edge directions (folded into 0–90°, binned at 0.5°). Takes the heaviest bin, then averages the nearby directions weighted by length. Falls back to X/Y. |
| `Extent(p, ax, out lo, out hi)` | Min and max of the projection of `p` onto `ax`. |
| `SegTouchesRect(a, b, mn, mx)` | True if a segment is inside, or crosses, an axis-aligned rectangle. Used to clip input to the scope. |

### 9.3 Pipeline (≈ lines 550–2000)

| Function | Line | Description |
|---|---|---|
| `Pipeline.GrowScope(im, pickedMn, pickedMx, s, u, ref mn, ref mx)` | 554 | Grows the scope to the ends of the structure it cuts, up to `ScopeGrowMaxIn` from the picked box. Returns true if it grew. |
| `Pipeline.Run(input, s)` | 569 | Entry point. Runs `RunOnce`. If `ConcealedBeamSpanIn > 0`, adds concealed beams and re-runs, for up to five passes. Draws concealed beams, moves labels off them, and optionally runs straight bars across them. |
| `MoveLabelsOffBeam(m, rect, u)` | 614 | Shifts a distribution dimension lying on a concealed beam clear of it, with its dots. |
| `RunStraightAcrossBeams(m, beams, s, u)` | 634 | Gives the two panels either side of a dividing beam one straight pair running across it. |
| `FindConcealedBeams(m, s, u)` | 657 | Finds the concealed beam for each over-long span (one per pass, unless draw-only). Places it at the centre, on a column, or aligned with a beam. |
| `ColumnNearCentre(m, sp, side1, side2, s, u, centre)` | 689 | Returns the centre of a column near the span's centre, within `ConcealedBeamColumnWithinIn`, else the centre. |
| `AlignedBeamBand(m, f, sp, end1, end2, w1, w2, s, u, out lo, out hi)` | 705 | Finds a pair of parallel lines, a beam width apart, framing into the span's sides. Prefers one along an opening's edge in the middle half. |
| `IsStraightSpan(f, L, s, u)` | 744 | True if a panel or span qualifies for straight bars: panel size limits, one-way rule, span limits, or the below-span limit. |
| `RunOnce(input, s)` | 752 | One full analysis, steps 0–8 in [§8](#8-processing-pipeline). |
| `BridgeBeamGaps(segs, s, u, m)` | 823 | Joins two facing free ends of one beam line with a gap up to `BridgeBeamGapsUpToIn`. |
| `FilterConnected(segs, snap, s, u, m)` | 859 | Union-find of touching segments. Keeps structural groups, rejects the rest, and reports each rejection. |
| `PairedFraction(list, pool, s, u)` (and 1-argument overload) | 910, 912 | Fraction of length with a parallel partner `MinBeamWidthIn`–`MaxBeamWidthIn` away. Used to detect face-style beams. |
| `ResolveBeamRepresentation(segs, s, u, m)` | 933 | Auto-detects faces vs. centre lines from the paired fraction (≥0.4 faces, ≤0.15 centre lines, between: faces with a warning). Converts centre lines only with an explicit width. |
| `CenterlinesToFaces(lines, w, snap)` | 960 | Offsets each centre line by ±w/2, extended by w/2 at each end. Adds a cap at free ends. |
| `Touch(p, q, snap)` | 977 | True if two segments touch within the snap tolerance. |
| `ExtractMarkers(segs, axX, s, u, m)` | 988 | Finds opening crosses among lines on beam/wall layers and other layers. Oblique lines with parallel faces stay as supports and are reported `UNRESOLVED`. |
| `MakeFace(loop, snap)` | 1026 | Builds a `Face` from a loop: area, simplified polygon, centroid, axes, metrics. |
| `Metrics(f)` | 1038 | Computes net area (minus holes), `ShortSide`, `LongSide`, `Fill` and mean thickness. |
| `AttachHoles(m)` | 1051 | Adds each outer loop as a hole of the smallest bounded face containing it. |
| `Classify(m, input, s, u, g)` | 1066 | Classifies each face in order: sliver, column footprint, strip, unresolved irregular region, then slab. Applies cross markers, opening labels and user decisions. |
| `MarkersFromLooseLines(m, input)` | 1122 | Opening crosses drawn on layers without a role. Both lines must be oblique to the panel axes, cross near their middles, and be at least half the panel diagonal. |
| `PromoteStripsBetweenBeams(m, s, u)` | 1151 | A strip wider than the strips or columns along both long sides is slab. Equal widths stay strips and are reported. |
| `LongOf(f, axis)` | 1186 | Extent of a face along an axis. |
| `BuildPanels(m, input, s, u)` | 1192 | Numbers panels, creates spans in X and Y, runs review and confirmation logic, settles continuations, builds bars, merges straight rows, shares stacked detail, and annotates. |
| `ShareStackedDetail(m, s, u)` | 1259 | Panels stacked on the same support lines take the smallest bend station and each other's extra bars. |
| `MergeStraightRows(m, s, u)` | 1293 | Neighbouring straight spans in a row share one pair, on the first panel's line. Labels yield to longer neighbours when `OneLabelPerStraightRow` is on. |
| `LabelFor(rules, inches)` | 1344 | Returns the text of the first rule that matches the length (with 0.05 in tolerance), else null. |
| `Annotate(m, s, u)` | 1354 | Adds station dimensions, distribution dimensions, dots, panel labels and opening names. Text comes only from the settings rules. Unlabelled spans are counted and reported. |
| `FarFaceOfEdge(m, edge, outer, d, s, u)` | 1461 | The far face of an edge strip or band, used to extend a dimension over it. |
| `MoveBarsOffLabel(m, p, sp, s, u)` | 1469 | Moves a straight pair toward one side of its panel to leave the centre clear for the label, if every segment stays allowed. |
| `ClearSpot(m, p, s, u)` | 1489 | Finds the spot nearest the panel's reference point where a two-line label fits inside the panel and clears every bar. |
| `BendStation(quarterIn, s)` | 1522 | Maps an L/4 value to a drafted station: rounding if `BendRoundToIn` is set, else the first table step whose limit it does not exceed, else exact. |
| `MoveToFit(m, r, s, u)` | 1531 | Tries bar lines 1 in apart, nearest first, and keeps the first whose bars all validate. Used when `MoveBarsToFit` is on. |
| `MakeBarsOrRollBack(m, r, s, u)` | 1555 | Builds bars. If the span was extended through an edge strip or band and that fails, retries with the extension rolled back to the span's own supports. |
| `PlaceSpan(m, f, c, d, v, dir, s, u)` | 1577 | Moves the bar line clear of any concealed beam. Evaluates it, and if it runs along a beam or column past a support, tries lateral shifts and keeps the one with the fewest extensions. |
| `Evaluate(m, f, c, d, v, dir, s, u)` | 1617 | Builds one `SpanResult` on a bar line: chord, supports and widths, what lies beyond each end, clearance, and span type with its reason. |
| `FaceAt(m, q, self)` | 1654 | The other bounded face containing `q`, or null. |
| `Beyond(m, f, outer, d, s, u, out end, out edge)` | 1663 | Classifies what lies beyond a span end: `EXT`, `OPENING`, `OTHER:<class>`, `EDGE` (a shallow strip then the building edge) or `CONT` (slab continues). |
| `ThroughNeighbour(m, f, outer, d, s, u, out end, out neighbour)` | 1681 | A shallow neighbour lying across the panel's whole width lets a crank run on to its far support. |
| `DirOf(d, g)` | 1700 | `"X"` or `"Y"` for a direction against a face's axes. |
| `SameBand(a, b, v, tol)` | 1702 | True if two faces' extents match along `v` within tolerance. |
| `Continuations(m, spans, s, u)` | 1712 | Lets longer spans claim the edge strips and bands beyond their ends. Returns the claims; `BuildPanels` confirms them after validation. |
| `MakeBars(m, r, s, u)` | 1746 | Builds the bars for one span: crank pair (or parallel pair), straight pair, extra bars, and continuity. Every segment is validated; a failed crank skips the span, a failed extra is dropped. |
| `SegmentAllowed(m, r, a, b, snap, endTol, isStart, isEnd, out at)` | 1873 | Splits a segment at every edge crossing and tests each piece against the permitted regions. Returns the first failing point. |
| `Permitted(m, r, q, inPanelRange)` | 1898 | A point is permitted inside the panel, or beyond its span range in a strip, column, or the edge/band/neighbour faces the bars run through. |
| `InteriorPoint(f)` | 1911 | Midpoint of the longest interior chord on nine scan lines, middle first. Used when the centroid is outside the panel. |
| `Chord(poly, p, d, out t1, out e1, out t2, out e2)` | 1933 | Nearest boundary hits along `d` through `p`, on each side, with the edge index. |
| `RegionAt(m, q, self)` | 1948 | Classifies a point: strip kind, class name, or `FREE`. |
| `Support(m, f, p, d, ei, s, u, out width)` | 1957 | Finds the support across an edge: a parallel face `MinBeamWidthIn`–`MaxBeamWidthIn` away, with its width. Returns `BEAM`, `WALL`, `COLUMN`, `FREE`, `OBLIQUE` or `NONE(...)`. |

### 9.4 Learning conventions — `StyleLearner` (≈ lines 2004–2195)

Only used when `LearnFromReference` is on. It reads conventions (never bar coordinates) from a completed area in the same drawing.

| Function | Description |
|---|---|
| `Chain(curves, tol)` | Joins reference polylines that touch within `tol` into runs. Straightens each run. |
| `Straighten(pts)` | Removes vertices that lie on a straight line within a small angle. |
| `Median(list)` | Median of a list. |
| `Learn(reference, curves, texts, dims, baseSettings, log)` | Learns: jog pattern (parallel or mirrored), bend anchor, a bend station table, straight-bar limits, continuity, mirrored-jog flip limit, concealed-beam style, and span/panel label rules from reference text. Returns a new settings object. It deep-copies settings through JSON. |
| `Widen(rules)` | Turns measured sizes into non-overlapping label ranges, each reaching halfway to the next size. |

### 9.5 Output, units, layers and the graph (≈ lines 2197–2416)

| Member | Description |
|---|---|
| `IOutputSink` | Interface for writing output: `EraseOwn(kind)`, `AddBar(tag, bar)`, `AddAnnot(annot)`. Lets the core run without AutoCAD. |
| `Generator.Apply(model, sink)` | Erases the previous `CRANK` output and writes every span's bars and every annotation. Always replaces previous output, even if nothing qualifies. |
| `LayerRoles.Glob(pattern)` | Converts a `*`/`?` pattern to a case-insensitive regex. |
| `LayerRoles.Resolve(layer, blockName, s)` | Role from the layer name, checked in order: opening, column, beam, wall, slab edge. If none matches, a block name matching `ColumnBlockNames` makes it a column. The plug-in's own layers never have a role. |
| `UnitStatus` | `Resolved` or `NeedsConfirmation`. |
| `UnitRules.Choices` | Keywords for `CRANKUNITS`, each with its units-per-inch value: Inch (1), Foot (1/12), Millimeter (25.4), Centimeter (2.54), Meter (0.0254). |
| `UnitRules.Resolve(insunits, lunits, settingsUpi, confirmedUpi, out upi, out note)` | Order: settings value, then INSUNITS (1 in, 2 ft, 4 mm, 5 cm, 6 m, 10 yd, 14 dm), then the confirmed value, else needs confirmation. LUNITS is display only and never used. |
| `Graph` (class) | Planar graph of snapped nodes and edges, each tagged with a role. |
| `Graph.Node(p)` | Finds or creates a node within the snap tolerance, using a spatial grid. |
| `Graph.Build(segs)` | Splits every segment at its crossings and at other segments' endpoints. Adds edges, preferring the beam role where roles conflict. |
| `Graph.PruneDangling(m)` | Repeatedly removes degree-1 nodes. Records the original free ends as `DanglingEnds` and `GAP` diagnostics, with the nearest other free end. |
| `Graph.TraceFaces()` | Walks the planar graph using angular ordering at each node, to find loops. Returns each loop with its connected-component id. |
| `Graph.RoleFraction(poly, role)` | Fraction of a polygon's boundary lying on edges of a role. Used to classify strips and columns. |

### 9.6 Self-tests — `SelfTest` (≈ lines 2420–3137)

`SelfTest.RunAll()` runs **155** `Check(...)` assertions on synthetic geometry, with a PASS/FAIL line for each. Helpers build test drawings: `Rect` (one panel in a beam frame), `TwoBay`, `Bands`, `EdgeStrip`, `EdgeStripLong`, `Confirmed`, `AddBox`, and `Crosses` (checks a bar against a predicate). `FakeSink` is an in-memory `IOutputSink` for stale-output tests. Coverage groups:

| Group | Examples |
|---|---|
| Faces and panels | One outer face, no unclassified faces, a single slab panel, fragmented faces, rotated plans |
| Spans and cranks | 120 × 96 clear spans, supports, jog at L/4, bars start at outer faces, 6 in between cranked parts |
| Extra bars | Only at exterior ends, from outer face to L/4 |
| Strips and edges | Edge strip continuation to the building edge, interior strips, strips between beams |
| Holes and islands | A ring is a strip, islands subtracted, no bar through a hole, notches |
| Centre lines | Stops with a message when no width is set, converts with 8 in |
| Frames and openings | Double-line frame rejected, crossed bay becomes opening, opening-layer outline, cross on a layer without a role |
| Failure handling | Skipped span with a reason, other direction unaffected, bars stay inside |
| Stale output | Zero spans removes previous bars, unrelated entities untouched, re-run has no duplicates |
| Units | INSUNITS undefined needs confirmation, confirmed scale used, settings override |
| Review cells | Unconfirmed small cell gets no bars, confirmed gets bars, marked void becomes opening |
| Roles | Column block on layer 0, concealed beam layer, plug-in layers have no role |
| Conventions | Jog at L/4, continuity, extras, default unchanged |
| Scope | Cut plan reported, grows to the structure, never past its limit |
| Continuations | Rolled-back continuation, claimant keeps bars |
| Styles | Parallel jogs, drafted stations, dashed cranks, linetype on extras |
| Straight bars | Under 8 ft straight, panel size limits, one-way rule |
| Bar sizes and labels | 90 × 60 one "Both ways" label, 8 mm and 10 mm rules, unlabelled spans reported |
| Concealed beams | 300 in span divided, none at exactly 180 in, column-based placement, aligned beams, draw-only, straight across |
| Through and gaps | Shallow neighbour crossing, beam gap of 6 in joined, 30 in left open |
| Learning | Reads mirrored jogs, bars follow the rule not the reference position |
| Auto-confirm | Small cell gets bars when openings are marked elsewhere, with a note |

### 9.7 AutoCAD command layer — `Commands` (≈ lines 3139–4017)

#### Command handlers

| Method | Description |
|---|---|
| `CrankVersion()` | `CRANKVERSION`. Prints build tag, DLL location, timestamp and SHA-256. |
| `CrankSelfTest()` | `CRANKSELFTEST`. Prints all self-test lines. |
| `CrankScope()` | `CRANKSCOPE`. Gets two corners with object snap disabled (OSMODE restored in `finally`). Normalises to the UCS, rejects zero-size boxes, and stores the box as an XRecord. |
| `CrankInspect()` / `CrankGenerate()` | Call `Execute` with `draw:false` / `draw:true`. |
| `CrankClear()` | `CRANKCLEAR`. Erases tagged `CRANK` and `INSPECT` entities whose centre is inside the scope. |
| `CrankVoid()` | `CRANKVOID`. Grows the scope, extracts, finds the panel under the picked point, asks for Void, Slab or Clear, updates the stored decision list and re-runs nothing (the user re-runs the command). Errors are reported without throwing. |
| `CrankUnits()` | `CRANKUNITS`. Stores the chosen units per inch. |

#### Analysis and output

| Method | Description |
|---|---|
| `Execute(cmd, draw)` | Shared body of `CRANKINSPECT` and `CRANKGENERATE`. Loads settings, reads the scope, confirms units, grows the scope, extracts input, learns style (if enabled), runs the pipeline, writes the report, then in one transaction: creates the layer(s), erases previous output, draws. A `Fatal` result stops before any drawing. Exceptions roll back the transaction and save an error report. |
| `LearnStyle(db, s, input, mn, mx, upi, unitNote, report)` | If `LearnFromReference` is on and a reference area exists outside the scope, extracts it with padding and calls `StyleLearner.Learn`. |
| `AcadSink` (class) | `IOutputSink` for AutoCAD. `EraseOwn` erases tagged entities. `AddBar` writes one polyline per part, with linetype if the entity exists. `AddAnnot` writes concealed-beam polylines (with a hatch), text, dimensions (with style, arrow, scale and colour overrides), MText, and dots. |
| `EnsureLinetype(tr, db, name)` | Returns true if the linetype exists, loading it from `acad.lin` if needed. |
| `DrawInspect(tr, ms, model, layer, s, u, labels)` | Draws inspection output: faces (columns and strips), panel outlines (slab in cyan, others in red), IDs, REVIEW/AUTO-CONFIRMED tags, centre lines, rejected segments, dangling ends (circles) and markers. Annotations are passed to the sink. |
| `Add(tr, ms, e, kind, tag)` | Appends an entity to model space and stamps it with the SLABCRANK XData (kind and tag). |
| `EraseOwn(tr, db, mn, mx, kind)` | Erases entities whose XData kind matches and whose bounds centre is inside the scope. |
| `GrowSavedScope(doc, s, upi, unitNote, ref mn, ref mx)` | Repeats `Pipeline.GrowScope` up to eight passes. If the box grew, stores the new `SCOPE` XRecord so `CRANKCLEAR` and re-runs see the whole structure. |

#### Input extraction

| Method | Description |
|---|---|
| `Extract(db, s, mn, mx, upi, unitNote)` | Builds `InputModel` from model space. Collects frozen and off layers, walks entities, reads stored user decisions (`DECISIONS`), and writes extraction notes (approximated curves, unsupported entities, ignored layers, and the layer counts). |
| `Walk(tr, btr, xf, parentLayer, blockName, depth, im, roleOf, ...)` | Recursive walk of model space and block references (up to depth 10). Layer 0 inherits the parent's layer. Text and MText become `Texts` (or `RefTexts`). Dimensions on reference-label layers are captured. Curves on the structure become `InSeg` or closed `Columns` and `OpeningPoints`. Lines with no role become `LooseLines` if they touch the scope. Hatches and dimensions on structural layers are ignored. Own-output layers are never read back. |
| `CurvePoints(tr, cv, ref curved)` | Converts any curve to points in WCS: exact vertices for lines and straight polyline segments; 8 subdivisions for curved polyline segments and 2D/3D polylines; 32 samples for arcs, circles, ellipses and splines. Increments `curved` for each approximated piece. |

#### Units and user input

| Method | Description |
|---|---|
| `GetUnits(doc, s, out upi, out note)` | Uses `UnitRules.Resolve`. If unresolved, asks once with `AskUnits` and stores the answer in the drawing. |
| `AskUnits(doc, out upi)` | Keyword prompt for unit choice. Stores the answer as a `UNITS` XRecord in the drawing. |

#### Storage, layers, settings and reports

| Method | Description |
|---|---|
| `Store(tr, db, create)` | Gets or creates the named-object dictionary `SLABCRANK` that holds `SCOPE`, `UNITS` and `DECISIONS`. |
| `WriteXrec(tr, dict, key, rb)` | Creates or updates an XRecord. |
| `TryGetScope(db, out mn, out mx)` | Reads the stored `SCOPE` box. |
| `EnsureRegApp(tr, db)` | Registers the `SLABCRANK` application name for XData. |
| `EnsureLayer(tr, db, name, color, out error)` | Creates the layer if needed. Fails with a message if it is locked or frozen. |
| `LoadSettings(ed, report)` | Reads `Documents\SlabCrank2027\settings.json`. Creates it from `Standard()` if missing. Ignores unknown keys but reports them. On error, uses built-in defaults and leaves the file unchanged. |
| `SaveReport(s, cmd, sb)` | Writes `<cmd>_<timestamp>.txt` to the report folder. Falls back to the temp folder, and never stops the drawing run. |
| `WriteReport(r, cmd, m, s, u, mn, mx)` | Writes the report: build, scope, conventions, diagnostics, then each panel with its spans, bend stations, and bars. |

---

## 10. Output, storage and reports

### 10.1 Drawing output

| Entity | Layer | Tag |
|---|---|---|
| Crank bars (`CRANK`), straight bars and extra bars | `SLABCRANK-GENERATED` (colour 3) | `P01-X-CRANK-1` etc. |
| Dimensions, labels, dots | `SLABCRANK-GENERATED` | `P01-X-station1`, `P01-X-distribution`, `P01-label`, `P01-X-dot` |
| Concealed beam outline and hatch | `SLABCRANK-CB` | `concealed-beam` |
| Concealed beam label | `SLABCRANK-CB` | `concealed-beam-label` |
| Inspection output (outlines, IDs, centre lines, gaps, markers) | `SLABCRANK-INSPECT` (colour 4) | `column`, `beam`, `P01`, `centre`, `rejected`, `gap`, `marker`, `label` |

Every entity carries XData on application `SLABCRANK`: `[kind, tag]`. `kind` is `CRANK` or `INSPECT`. Only entities with the matching kind inside the scope are erased.

### 10.2 Drawing-level storage

Stored in the drawing's named-object dictionary under `SLABCRANK`:

| XRecord | Content |
|---|---|
| `SCOPE` | Two corner points of the scope rectangle. |
| `UNITS` | Units per inch confirmed for this drawing. |
| `DECISIONS` | Pairs of `(1 = void | 0 = slab, point)` from `CRANKVOID`. |

### 10.3 Reports

Each `CRANKINSPECT` and `CRANKGENERATE` writes a text report to `Documents\SlabCrank2027\reports\` (or `ReportFolder`). Errors write `<cmd>_error_<timestamp>.txt`. The report includes:

- Build tag, scope and conventions.
- **Diagnostics**: every `Input`, `REJECTED`, `GAP`, `UNRESOLVED`, `SCOPE`, `LABELS`, `Islands`, `Faces` count, `Style` and `Settings` line.
- **Panels**: class, centroid, size in inches, fill, and notes.
- **Spans**: direction, L, type, supports and widths, what lies beyond each end, shift, and the reason.
- **Bars**: each bar's kind and vertices.

---

## 11. Self-tests

Run `CRANKSELFTEST` in AutoCAD. Each line is `PASS` or `FAIL` with a name and detail. The test drawings are synthetic (they do not touch the drawing). They run the same `Pipeline.Run` that the commands use, and cover everything in [§9.6](#96-self-tests--selftest-≈-lines-2420-3137).

Any `FAIL` means the change broke a documented rule. Investigate before drawing.

---

## 12. Known limitations and developer notes

**Limitations (from the code and its comments)**

- **Windows and AutoCAD 2027 only.** The plug-in cannot be built or tested on macOS.
- **Schematic only.** Bar diameters and spacing come only from user rules. Structural adequacy is not checked.
- **Curved geometry is approximated** by chords (8 or 32 samples). The report counts approximated curves.
- **Drawing units must be known.** If INSUNITS is unset and no value is stored, the command asks. LUNITS is never used.
- **Missing beam faces** merge panels with beam strips. The result is reported `UNRESOLVED`, not drawn.
- **Small enclosed cells need a decision.** Without a `CRANKVOID` decision (or the auto-confirm rule), a cell that is 72 in or less is not drawn.
- **Centre-line beams need a width** (`CenterlineBeamWidthIn`). Widths are never guessed.
- **The scope must contain the whole structure.** Open line ends on the scope boundary are reported.

**Developer notes**

- **Default and file values differ.** The class defaults (e.g. `BendAnchor = "Middle"`, `ConcealedBeamSpanIn = 0`) are used only if a key is missing from the file. `settings.json` is the source of truth for the agreed standard.
- **`Standard()` and `settings.json` should stay in step.** `Standard()` seeds new machines, while the repo's `settings.json` is what users actually edit.
- **Pure core, impure shell.** Keep AutoCAD types out of `SlabCrank.Core`. Test new logic through `SelfTest` with `Rect`/`TwoBay`-style helpers and `FakeSink`.
- **Output is always replaced.** `Generator.Apply` and `Execute` erase the previous output first, even when nothing qualifies, so no stale bars remain.
- **Every new value must be an explicit setting.** The design rule is that engineering values are never derived from geometry.
- **Line numbers in this document** are from version 1.9.2 and will drift as the file changes.
