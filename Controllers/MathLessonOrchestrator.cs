using Azure.AI.OpenAI;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using System.Net.Http;
using System.Text;
using System.Text.RegularExpressions;

namespace plato18api.Controllers;

public class MathLessonOrchestrator
{
    private readonly OpenAIClient _openAiClient;
    private readonly string _falAiKey;
    private const string Model = "gpt-5";
    private const string FalEndpoint = "https://fal.run/fal-ai/nano-banana-2";

    // Phase 1 — one-line descriptions for the cheap planning call
    private static readonly Dictionary<string, string> _desc = new()
    {
        ["countingObjects"]   = "Objects arranged in groups with optional highlighting — counting, addition, division basics",
        ["tenFrame"]          = "10-cell grid showing number bonds and complement — numbers to 10 or 20",
        ["numberLine"]        = "Horizontal axis with tick marks, labelled points, and jump arrows — fractions, integers, decimals, operations",
        ["fractionBar"]       = "Horizontal bar split into equal parts with shading — comparing and understanding fractions",
        ["arrayGrid"]         = "Dot/cell rows × columns grid — multiplication as repeated addition",
        ["placeValueBlocks"]  = "Base-10 blocks (hundreds, tens, ones) — place value and decomposition",
        ["balanceScale"]      = "Two-pan balance for algebraic equations — solving for unknowns",
        ["ratioBar"]          = "Two horizontal bars comparing two quantities — ratios and proportions",
        ["doubleNumberLine"]  = "Two parallel number lines for proportional reasoning — rates, unit conversion",
        ["angleDiagram"]      = "Rays from a vertex with arc labels — angles, angle types, complementary/supplementary",
        ["coordinatePlane"]   = "x-y grid with points, lines, circles, parabolas — graphing and coordinate geometry",
        ["barChart"]          = "Vertical bars for categorical data, supports grouped/double bar — frequency, comparison, statistics",
        ["rightTriangle"]     = "Right triangle with labelled sides and right-angle box — Pythagoras, basic trigonometry",
        ["triangle"]          = "General triangle (equilateral/isosceles/scalene) with angle arcs, side labels, altitude/median constructions",
        ["polygonDiagram"]    = "Any polygon (rectangle, hexagon, rhombus, etc.) with side/angle labels and optional diagonals — perimeter, area, properties",
        ["shapeSet"]          = "Collection of named 2D shapes for classification — geometry recognition",
        ["circleSketch"]      = "Circle with opt-in radius, diameter, sector, arc, chord, tangent — circle properties and mensuration",
        ["parallelLines"]     = "Two parallel lines cut by a transversal showing 8 angle positions — alternate, corresponding, co-interior angle relationships",
        ["pieChart"]          = "Animated pie/donut chart with labelled segments — data interpretation, percentages",
        ["histogram"]         = "Touching bars with class intervals and optional frequency polygon — frequency distribution, statistics",
        ["threeDShape"]       = "3D shape drawn as 2D projection (cylinder, cone, sphere, cuboid, prism) — surface area, volume",
        ["heightsDistance"]   = "Right triangle showing angle of elevation or depression — trigonometry real-world applications",
        ["dualTriangle"]      = "Two triangles side-by-side with matching marks — congruence and similarity (SSS/SAS/ASA/AAS/RHS)",
        ["algebraicTiles"]    = "Area model tiles for (a+b)², (a-b)², (a+b)(a-b) — algebraic identities visualised",
        ["vennDiagram"]       = "Two labelled overlapping circles showing set elements — sets, intersection, union, complement",
        ["treeDiagram"]       = "Branching tree for probability outcomes or factor trees — probability, combinations",
    };

    // Grade-band to available sketch types
    private static readonly Dictionary<string, List<string>> _gradeSketches = new()
    {
        ["1-2"]    = new() { "countingObjects", "tenFrame", "numberLine", "shapeSet", "fractionBar" },
        ["3-5"]    = new() { "numberLine", "fractionBar", "arrayGrid", "placeValueBlocks", "barChart",
                             "shapeSet", "polygonDiagram", "triangle", "circleSketch", "pieChart" },
        ["6-8"]    = new() { "numberLine", "balanceScale", "ratioBar", "doubleNumberLine", "angleDiagram",
                             "coordinatePlane", "rightTriangle", "triangle", "polygonDiagram", "circleSketch",
                             "parallelLines", "pieChart", "histogram", "barChart", "vennDiagram",
                             "threeDShape", "dualTriangle" },
        ["9-10"]   = new() { "rightTriangle", "triangle", "coordinatePlane", "balanceScale", "angleDiagram",
                             "polygonDiagram", "circleSketch", "histogram", "pieChart", "heightsDistance",
                             "dualTriangle", "algebraicTiles", "threeDShape", "treeDiagram", "parallelLines" },
        ["default"] = new() { "numberLine", "balanceScale", "rightTriangle", "triangle", "fractionBar",
                              "arrayGrid", "coordinatePlane", "angleDiagram", "polygonDiagram", "circleSketch" },
    };

    // Phase 2 — full schema strings (only the selected types are injected)
    private static readonly Dictionary<string, string> _schema = new()
    {
        ["countingObjects"]  = "countingObjects  : { objects: N, groups: [{count, color?, label?}]?, highlightObjectIds: [1-based-indices]? }",

        ["tenFrame"]         = "tenFrame         : { totalCells: 10, filledCells: N, highlightCells: [1-based-indices]?, label: \"...\"? }",

        ["numberLine"]       = "numberLine       : { min: N, max: N, tickStep: N, points: [{value, label}]?, arrows: [{from, to, label}]? }",

        ["fractionBar"]      = "fractionBar      : { numerator: N, denominator: N, label: \"...\"?, compareBar: {numerator, denominator, label}? }",

        ["arrayGrid"]        = "arrayGrid        : { rows: N, columns: N, rowLabel: \"...\"?, columnLabel: \"...\"?, cellLabelMode: \"none\" }",

        ["placeValueBlocks"] = "placeValueBlocks : { hundreds: N?, tens: N?, ones: N?, label: \"...\"? }",

        ["balanceScale"]     = "balanceScale     : { left: [{label, type: \"variable\"|\"number\"}], right: [{label, type}] }",

        ["ratioBar"]         = "ratioBar         : { leftLabel: \"...\", rightLabel: \"...\", leftValue: N, rightValue: N, unit: \"...\"? }",

        ["doubleNumberLine"] = "doubleNumberLine : { topLabel: \"...\", bottomLabel: \"...\", topTicks: [N,...], bottomTicks: [N,...], highlightPair: [topIdx,bottomIdx]? }",

        ["angleDiagram"]     = "angleDiagram     : { vertex: \"O\", rays: [{id, angle: degrees_from_right, label}], angles: [{id, from, to, label}] }",

        ["coordinatePlane"]  =
            "coordinatePlane  : { xRange: [min,max], yRange: [min,max], points: [{x,y,label}]?,\n"
            + "  line: {equation,throughPoints:[[x1,y1],[x2,y2]]}?,\n"
            + "  lines: [{equation,throughPoints:[[x1,y1],[x2,y2]],color?}]?,\n"
            + "  circle: {cx,cy,r,color?}?,\n"
            + "  curve: {type:\"parabola\",a:N,h:N,k:N,color?}? }\n"
            + "  throughPoints MUST use array format [[x1,y1],[x2,y2]], NOT object format.\n"
            + "  revealOrder: [\"axes\",\"points\",\"line\",\"lines\",\"circle\",\"curve\"]",

        ["barChart"]         =
            "barChart         : { categories: [\"...\"], values: [N,...], yMax: N?, label: \"...\"?,\n"
            + "  groups: [{label:\"...\",values:[N,...]}]?, seriesLabels:[\"...\"]?, seriesColors:[\"#hex\"]? }\n"
            + "  Use groups[] for a double/grouped bar chart (each group = one category with multiple bars).\n"
            + "  Use categories[]+values[] for a simple single-series bar chart.",

        ["rightTriangle"]    =
            "rightTriangle    : { points: {A:[x,y],B:[x,y],C:[x,y]}, labels: {AB,AC,BC,angleA?}, showRightAngle: true }\n"
            + "  IMPORTANT: points are SVG pixel coordinates in a 480×320 canvas. Use values like A:[100,240], B:[100,80], C:[380,240]. NEVER use real-world units (cm, m) as coordinates.",

        ["triangle"]         =
            "triangle         : { points: {A:[x,y],B:[x,y],C:[x,y]}, labels: {AB?,BC?,CA?},\n"
            + "  angles: {A?,B?,C?}, rightAngleAt: \"A\"|\"B\"|\"C\"|null, showArcAt: [\"A\",\"B\",\"C\"],\n"
            + "  triangleType: \"equilateral\"|\"isosceles\"|\"scalene\"|null,\n"
            + "  hideSides: bool?, constructions: [{type:\"altitude\"|\"median\",from:\"A\"|\"B\"|\"C\",label?:\"h\",color?:\"#hex\"}]? }\n"
            + "  IMPORTANT: points are SVG pixel coordinates in a 480×310 canvas. Use values like A:[100,240], B:[240,60], C:[380,240]. NEVER use real-world units (cm, m) as coordinates.",

        ["polygonDiagram"]   =
            "polygonDiagram   : { shape: \"square\"|\"rectangle\"|\"triangle\"|\"pentagon\"|\"hexagon\"|\"rhombus\"|\"parallelogram\"|\"trapezoid\"|\"octagon\",\n"
            + "  width: N?, height: N?, labels: [sideLabel,...], angleLabels: [angleLabel,...],\n"
            + "  showArea: bool, fillColor: \"#hex\", perimeter: \"...\"?,\n"
            + "  diagonals: [[vertexIdx,vertexIdx],...]? }\n"
            + "  NEVER use polygonDiagram to represent a circle.",

        ["shapeSet"]         = "shapeSet         : { shapes: [\"circle\",\"square\",\"triangle\",...], labels: [\"...\",...], highlightShape: \"shapeName\"? }",

        ["circleSketch"]     =
            "circleSketch     : ALL fields are opt-in — omit any field and it will not render.\n"
            + "  { radius: N, fillColor: \"#hex\"?, strokeColor: \"#hex\"?,\n"
            + "    showCenter: bool?, centerLabel: \"O\"?,\n"
            + "    radii: [{angle: degrees, label: \"r\"?}]?,\n"
            + "    showDiameter: bool?, diameterLabel: \"d\"?,\n"
            + "    sector: { startAngle:degrees, endAngle:degrees, fillColor:\"#hex\"?, showAngleArc:bool?, angleLabel:\"60 degrees\"? }?,\n"
            + "    arc: { startAngle:degrees, endAngle:degrees, color:\"#hex\"?, label:\"arc\"? }?,\n"
            + "    chords: [{startAngle:degrees, endAngle:degrees, label?:\"PQ\"}]?,\n"
            + "    tangents: [{angle:degrees, label?:\"t\"}]?,\n"
            + "    label: \"...\"? }\n"
            + "  Angles: degrees counter-clockwise from right (0=right, 90=top, 180=left, 270=bottom).\n"
            + "  revealOrder keys: \"circle\", \"radii\", \"sector\", \"arc\", \"label\".\n"
            + "  Examples:\n"
            + "    radius only: { radius:90, showCenter:true, centerLabel:\"O\", radii:[{angle:0,label:\"r\"}] }\n"
            + "    sector 60°: { radius:90, radii:[{angle:0},{angle:60}], sector:{startAngle:0,endAngle:60,fillColor:\"#fde68a\",showAngleArc:true,angleLabel:\"60 degrees\"} }\n"
            + "    arc: { radius:90, arc:{startAngle:0,endAngle:120,color:\"#ef4444\",label:\"arc\"} }\n"
            + "    chord: { radius:90, chords:[{startAngle:30,endAngle:150,label:\"PQ\"}] }\n"
            + "    tangent: { radius:90, showCenter:true, centerLabel:\"O\", radii:[{angle:60}], tangents:[{angle:60,label:\"t\"}] }\n"
            + "    plain circle: { radius:90 }",

        ["parallelLines"]    =
            "parallelLines    : { transversalAngle: degrees_from_horizontal (e.g. 55),\n"
            + "  line1Label: \"ℓ₁\"?, line2Label: \"ℓ₂\"?,\n"
            + "  angleLabels: { a?:\"50°\",b?:\"130°\",c?:\"130°\",d?:\"50°\",e?:\"50°\",f?:\"130°\",g?:\"130°\",h?:\"50°\" }?,\n"
            + "  highlightGroup: \"alternate\"|\"corresponding\"|\"co-interior\"|\"vertically-opposite\"|null,\n"
            + "  label: \"...\"? }\n"
            + "  Positions at intersection 1 (top line): a=upper-left, b=upper-right, c=lower-right, d=lower-left.\n"
            + "  Positions at intersection 2 (bottom line): e=upper-left, f=upper-right, g=lower-right, h=lower-left.\n"
            + "  Alternate interior: {d,f} and {c,e} (equal). Corresponding: {a,e},{b,f},{c,g},{d,h} (equal). Co-interior: {c,f},{d,e} (sum=180).",

        ["pieChart"]         =
            "pieChart         : { segments: [{label:\"...\",value:N,color?:\"#hex\"}], showPercentages:bool?, showLegend:bool?, donut:bool?, title:\"...\"? }\n"
            + "  Values are raw numbers — the component normalises to 360°.\n"
            + "  revealOrder: [\"segments\",\"labels\",\"legend\"]",

        ["histogram"]        =
            "histogram        : { intervals: [{from:N,to:N,frequency:N}], showFrequencyPolygon:bool?, xlabel:\"...\"?, ylabel:\"Frequency\"?, title:\"...\"? }\n"
            + "  Bars are drawn touching (no gap between adjacent bars).\n"
            + "  Frequency polygon connects midpoints of bar tops with a line.",

        ["threeDShape"]      =
            "threeDShape      : { shape: \"cylinder\"|\"cone\"|\"sphere\"|\"cuboid\"|\"triangularPrism\",\n"
            + "  labels: {height?:\"h\",radius?:\"r\",length?:\"l\",width?:\"w\",slantHeight?:\"l\"}?,\n"
            + "  showFormula: bool? }",

        ["heightsDistance"]  =
            "heightsDistance  : { type: \"elevation\"|\"depression\", angle: degrees,\n"
            + "  baseLabel: \"d\"?, heightLabel: \"h\"?, hypotLabel: \"\"?,\n"
            + "  objectLabel: \"Tower\"?, observerLabel: \"A\"?,\n"
            + "  showTrigRatio: bool?, angleLabel: \"θ\"? }",

        ["dualTriangle"]     =
            "dualTriangle     : {\n"
            + "  left:  {points:{A:[x,y],B:[x,y],C:[x,y]}, labels:{AB?,BC?,CA?}, angles?:{A?,B?,C?}, fillColor?:\"#hex\"},\n"
            + "  right: {points:{A:[x,y],B:[x,y],C:[x,y]}, labels:{AB?,BC?,CA?}, angles?:{A?,B?,C?}, fillColor?:\"#hex\"},\n"
            + "  relationship: \"congruent\"|\"similar\"|null,\n"
            + "  criteria: \"SSS\"|\"SAS\"|\"ASA\"|\"AAS\"|\"RHS\"|null }",

        ["algebraicTiles"]   =
            "algebraicTiles   : { identity: \"(a+b)^2\"|\"(a-b)^2\"|\"(a+b)(a-b)\", a:\"x\"?, b:\"3\"?, showExpansion:bool? }\n"
            + "  Renders a color-coded area model. The identity field drives which tiles appear.",

        ["vennDiagram"]      =
            "vennDiagram      : { setA:\"Set A\", setB:\"Set B\",\n"
            + "  onlyA:[\"item1\",...], onlyB:[\"item1\",...], both:[\"shared1\",...],\n"
            + "  neither?:[\"item1\",...], title?:\"...\" }",

        ["treeDiagram"]      =
            "treeDiagram      : { root:\"Start\",\n"
            + "  branches:[{label:\"H\", probability?:\"1/2\", children:[{label:\"H\",probability?:\"1/4\"},{label:\"T\",probability?:\"1/4\"}]},\n"
            + "            {label:\"T\", probability?:\"1/2\", children:[...]}] }",
    };

    // ── Shared lesson structure rules (same for all topics) ──────────────────
    private const string LessonRules =
        "=== ANIMATION SCHEMA ===\n"
        + "animation: { enabled: true, revealOrder: [\"fieldName\",...], highlight: \"fieldName\"? }\n"
        + "revealOrder entries match data field names (e.g. \"axes\", \"ticks\", \"points\", \"filledCells\", \"rows\", \"bars\", \"shading\").\n\n"

        + "=== OVERLAY / PERSIST SCHEMA ===\n"
        + "To build a diagram across slides (e.g. triangle then add altitude):\n"
        + "- Add \"persist\": true to the BASE slide (saves it as the frozen background).\n"
        + "- Add \"overlay\": true to the NEXT slide (renders frozen base behind the new sketch).\n"
        + "- On the overlay slide set hideSides: true in triangle data so sides are not redrawn.\n"
        + "- Example: slide N = triangle persist:true. Slide N+1 = triangle overlay:true, hideSides:true, constructions:[{type:\"altitude\",from:\"A\",label:\"h\"}].\n\n"

        + "=== mathEquation MODULE ===\n"
        + "Use module \"mathEquation\" whenever introducing or deriving a formula and NO diagram is needed.\n"
        + "ONE equation per slide. For a multi-step derivation, use one mathEquation slide per step — each step gets its own text narrating that specific equation.\n"
        + "{ \"module\": \"mathEquation\", \"text\": \"avatar narrates this equation aloud\",\n"
        + "  \"equations\": [\"A = \\\\pi r^{2}\"],\n"
        + "  \"explanation\": \"optional screen note shown below the equation\" }\n"
        + "CONTINUITY RULE: in a derivation sequence, each slide must include the previous step's equation first so the student sees where we came from. Example:\n"
        + "  Slide N:   equations: [\"x^{2} - 5x + 6 = 0\"]\n"
        + "  Slide N+1: equations: [\"x^{2} - 5x + 6 = 0\", \"(x-2)(x-3) = 0\"]   ← previous + new\n"
        + "  Slide N+2: equations: [\"(x-2)(x-3) = 0\", \"x = 2 \\\\text{ or } x = 3\"]  ← previous + new\n"
        + "  This gives the student a running chain — never show a step in isolation without the line it came from.\n"
        + "KaTeX syntax: fractions \\frac{a}{b}, sqrt \\sqrt{x}, powers x^{2}, \\pm, \\cdot, \\pi, etc.\n"
        + "text MUST read the equation aloud in full spoken English AND explain what it means — never write a vague setup line:\n"
        + "  WRONG: 'Here is the area formula.'\n"
        + "  WRONG: 'We start from the circle area formula.'\n"
        + "  RIGHT:  'The area of a circle equals pi times r squared — this tells us that the space enclosed by the circle grows with the square of its radius, so doubling the radius gives four times the area, not twice.'\n"
        + "Use mathEquation for: formula introduction, derivation steps, formula summary.\n"
        + "Do NOT force a diagram sketch when the concept is purely algebraic — use mathEquation instead.\n\n"

        + "=== sketchAvatar MODULE ===\n"
        + "Use \"sketchAvatar\" instead of \"avatar\" when narrating a concept that has a concrete real-world visual.\n"
        + "MANDATORY: every lesson must contain at least 1 sketchAvatar slide. Prefer 2-3 across the lesson — typically for the opening real-world hook and for key concept explanation slides.\n"
        + "Use plain \"avatar\" for: transitions, praise, summaries, or anything purely verbal with no visual anchor.\n"
        + "{ \"module\": \"sketchAvatar\", \"text\": \"avatar speech\", \"url\": \"title:...|Bullet 1|Bullet 2\",\n"
        + "  \"sketchDescription\": \"plain English scene to sketch — no math notation, no labels\" }\n"
        + "sketchDescription must describe a concrete visual scene, not a formula:\n"
        + "  WRONG: \"a parabola with vertex below the x-axis\"\n"
        + "  RIGHT:  \"a ball thrown upward tracing a curved arc through the air before falling back to the ground\"\n"
        + "  WRONG: \"the quadratic formula\"\n"
        + "  RIGHT:  \"a student at a chalkboard working through steps of a calculation\"\n"
        + "The sketch is generated as a soft pencil-and-watercolor illustration — keep descriptions visual and scene-based.\n\n"

        + "=== SKETCH TYPE RESTRICTIONS ===\n"
        + "WARNING — balanceScale:\n"
        + "  ONLY use balanceScale for simple LINEAR equations (e.g. 2x + 3 = 7, x - 4 = 10).\n"
        + "  NEVER use balanceScale for quadratic expressions, polynomial equations, or any expression with x² or higher powers.\n"
        + "  For quadratic equations (ax² + bx + c = 0), factoring steps, or discriminant calculations: use mathEquation or coordinatePlane.\n"
        + "  Reason: a balance scale can only represent equality of two sums, not the structure of a parabola or factored product.\n\n"

        + "=== STORYTELLING AND NARRATIVE ===\n"
        + "Every lesson must tell a complete story — not a textbook recitation.\n"
        + "- Open with a surprising real-world fact, a mystery, or a relatable scenario BEFORE any formula or diagram. Make the student wonder: 'How do we figure that out?'\n"
        + "- Every slide transition must feel like turning the page of a story. Use phrases like: 'But here's the twist...', 'Now watch what happens when...', 'This is where it gets really clever...', 'Remember the problem we started with? Here's the connection...'\n"
        + "- Build suspense before revealing answers. Pose the question, let it hang, then resolve it with the diagram or formula.\n"
        + "- The closing avatar slide MUST complete the story arc: refer back to the opening real-world hook by name and show exactly how the math we learned solves it.\n"
        + "- Give each lesson a narrative spine: Problem → Investigation → Discovery → Mastery → Application.\n\n"

        + "=== DEPTH REQUIREMENTS ===\n"
        + "For every core concept in the lesson:\n"
        + "- Explain WHY the rule or formula works, not just what it is. 'The quadratic formula works because we complete the square — every quadratic is secretly a perfect square in disguise.'\n"
        + "- Give a concrete numerical example woven into the diagram or the spoken text.\n"
        + "- Mention at least one real-world application in the avatar text (e.g. 'Architects use this to calculate roof slopes', 'Economists model supply curves using parabolas').\n"
        + "- Address a common misconception where relevant (e.g. 'Students often think you can divide by a variable — but only if you are certain it is not zero').\n\n"

        + "=== LESSON STRUCTURE RULES ===\n"
        + "1. Open with 1-2 avatar slides: real-world hook or relatable mystery. Never open with a formula.\n"
        + "2. 1-2 mathSketch explanation slides to introduce diagram elements.\n"
        + "3. Worked example: sequence of mathSketch slides, one reasoning step per slide. Repeat full diagram data on every slide reusing the same diagram.\n"
        + "4. After every 1-2 steps add a checkpoint: mathSketch with bottomPanel.type \"question\".\n"
        + "5. Introduce formula using mathEquation (not mathSketch). Reveal steps one by one with revealMode:\"oneByOne\".\n"
        + "6. Scatter 3-4 interactivequestion slides through the lesson.\n"
        + "7. Practice problem near the end: mathSketch, no highlight, question panel with no hints.\n"
        + "8. Close with avatar summary slide that closes the story arc, then recommendation slide.\n"
        + "9. Generate at least 15 slides total.\n\n"

        + "=== SPOKEN MATH NOTATION — MANDATORY ===\n"
        + "The text field is read aloud by the avatar. NEVER write LaTeX, symbols, superscripts, or any math notation in text.\n"
        + "Every math expression MUST be converted to natural spoken English:\n"
        + "  x^2 or x²       → 'x squared'\n"
        + "  x^3             → 'x cubed'\n"
        + "  x^n (n >= 4)    → 'x to the power n'\n"
        + "  \\frac{a}{b}     → 'a over b'\n"
        + "  \\sqrt{x}        → 'the square root of x'\n"
        + "  \\sqrt[3]{x}     → 'the cube root of x'\n"
        + "  \\pm             → 'plus or minus'\n"
        + "  \\pi             → 'pi'\n"
        + "  \\cdot or \\times → 'times'\n"
        + "  90° / 90 degrees → 'ninety degrees'\n"
        + "  \\leq            → 'less than or equal to'\n"
        + "  \\geq            → 'greater than or equal to'\n"
        + "  \\neq            → 'not equal to'\n"
        + "  \\approx         → 'approximately'\n"
        + "  \\infty          → 'infinity'\n"
        + "  \\theta          → 'theta'   \\alpha → 'alpha'   \\beta → 'beta'\n"
        + "  a_1             → 'a one'   a_n → 'a n'\n"
        + "  (x-2)           → 'the quantity x minus two'  — NEVER say 'open parenthesis' or 'close parenthesis'\n"
        + "  (x-2)(x-3)      → 'the quantity x minus two, times the quantity x minus three'\n"
        + "  (a+b)^2         → 'the quantity a plus b, squared'\n"
        + "  WRONG: 'We solve x^2 - 5x + 6 = 0'\n"
        + "  RIGHT:  'We solve x squared minus five x plus six equals zero'\n"
        + "  WRONG: 'Use x = \\frac{-b \\pm \\sqrt{b^2-4ac}}{2a}'\n"
        + "  RIGHT:  'Use x equals negative b, plus or minus the square root of b squared minus four a c, all divided by two a'\n"
        + "  WRONG: 'open parenthesis x minus two close parenthesis open parenthesis x minus three close parenthesis equals zero'\n"
        + "  RIGHT:  'the quantity x minus two, times the quantity x minus three, equals zero'\n\n"

        + "=== FIELD RULES ===\n"
        + "- text = what the avatar says aloud. STRICT MINIMUM LENGTHS — short speech is a critical failure:\n"
        + "    mathSketch slides:   at least 3 full sentences and at least 60 words.\n"
        + "    mathEquation slides: at least 2 full sentences explaining each equation as you reveal it.\n"
        + "    avatar slides:       at least 2 full sentences.\n"
        + "  Required structure for every mathSketch text field:\n"
        + "    Sentence 1 — describe EXACTLY what is shown in the diagram: name every labelled element, state the values.\n"
        + "    Sentence 2 — explain WHY this step works mathematically, not just what it is.\n"
        + "    Sentence 3+ — connect to real-world context, flag a common mistake, or set up what comes next.\n"
        + "  WRONG (one line): 'Here we plot the parabola.'\n"
        + "  RIGHT (three sentences, 60+ words): 'On this coordinate plane you can see the parabola y equals x squared minus five x plus six, opening upward with its vertex sitting just below the x-axis. The curve crosses the x-axis at exactly two points, and those crossing points are the solutions we are looking for. This is the heart of solving a quadratic — we are asking: where does this curve touch zero?'\n"
        + "- SVG labels = short plain strings only (these are NOT spoken): 6 cm, x, A, B, C, ?, base, height.\n"
        + "- bottomPanel.type: explanation | question | equation | feedback | freeText.\n"
        + "- For freeText panels: include correctAnswer field and optional topic field.\n"
        + "- layout: \"persistentTop\" for worked examples. \"fullDiagram\" for intro/concept slides with no interaction.\n"
        + "  \"equationTop\" — shows a KaTeX equation strip above the diagram and below it the question panel.\n"
        + "  Use equationTop when you want to show the formula AND a diagram AND a question on the same slide.\n"
        + "  For equationTop: add top-level \"equations\": [\"KaTeX string\"] alongside sketchType and bottomPanel.\n"
        + "  RULE: whenever a question asks the student to reason about a formula (e.g. 'what happens when r doubles?', 'which value of x satisfies this?'), use equationTop so the relevant formula is visible on screen. NEVER ask a formula-reasoning question on persistentTop without the formula shown — the student has nothing to reason from.\n"
        + "- For interactivequestion: text = avatar spoken intro (1-2 sentences), question = screen question (no prefix), url = correct answer.\n"
        + "- Do NOT use images or videos for core math diagrams.\n\n"

        + "=== OUTPUT FORMAT ===\n"
        + "Output a JSON array only. No markdown fences. No text outside the array.\n\n"

        + "=== EXAMPLE TRANSCRIPT (abridged) ===\n"
        + "[\n"
        + "{ \"text\": \"Let's get started!\", \"module\": \"start\" },\n"
        + "{ \"text\": \"Imagine you have apples to share equally among friends. Division is exactly the tool we use whenever we need to split a total into equal groups.\", \"module\": \"avatar\", \"url\": \"title:Sharing Equally|Division splits a total into equal groups\" },\n"
        + "{ \"text\": \"Let me check what you already know before we dive in.\", \"module\": \"interactivequestion\", \"question\": \"If you have 12 apples and share them with 3 friends, how many does each get?\", \"url\": \"4\" },\n"
        + "{ \"text\": \"Look at this balance scale — on the left we have x plus 3, and on the right we have 7. For the scale to stay balanced, both sides must always remain equal. So whatever we do to one side, we must do to the other.\", \"module\": \"mathSketch\", \"sketchType\": \"balanceScale\", \"layout\": \"persistentTop\", \"data\": { \"left\": [{\"label\": \"x\", \"type\": \"variable\"}, {\"label\": \"3\", \"type\": \"number\"}], \"right\": [{\"label\": \"7\", \"type\": \"number\"}] }, \"animation\": { \"enabled\": true }, \"bottomPanel\": { \"type\": \"question\", \"text\": \"To find x, what should we do to both sides?\", \"options\": [\"Add 3\",\"Subtract 3\",\"Multiply by 3\",\"Divide by 3\"], \"correctAnswer\": \"Subtract 3\" } },\n"
        + "{ \"text\": \"Excellent work today! We started from a real-world problem and built our way up to solving equations systematically.\", \"module\": \"avatar\", \"url\": \"title:Summary|Key steps we used|Real-world uses\" },\n"
        + "{ \"text\": \"Would you like to explore more?\", \"module\": \"recommendation\", \"options\": \"topic1;topic2;topic3;topic4\" },\n"
        + "{ \"text\": \"Thank you for learning with me today.\", \"module\": \"end\" }\n"
        + "]";

    public MathLessonOrchestrator(OpenAIClient openAiClient, string falAiKey = "")
    {
        _openAiClient = openAiClient;
        _falAiKey = falAiKey;
    }

    private List<string> GetGradeSketches(string gradeBand) =>
        _gradeSketches.TryGetValue(gradeBand, out var list) ? list : _gradeSketches["default"];

    // ── Phase 1: cheap planning call (~100 token response) ───────────────────
    public async Task<List<string>> PlanLessonAsync(string topic, string gradeBand)
    {
        var available = GetGradeSketches(gradeBand);
        var descLines = string.Join("\n", available
            .Where(k => _desc.ContainsKey(k))
            .Select(k => $"- {k}: {_desc[k]}"));

        var opts = new ChatCompletionsOptions { Temperature = 0f, MaxTokens = 120 };
        opts.Messages.Add(new ChatMessage(ChatRole.System,
            "You are a math lesson planner. Respond with a JSON array of strings only. No markdown, no explanation."));
        opts.Messages.Add(new ChatMessage(ChatRole.User,
            $"Topic: {topic}\nGrade band: {gradeBand}\n\n"
            + $"Available sketch types:\n{descLines}\n\n"
            + "Pick 3 to 6 sketch types that best illustrate this topic visually. "
            + "Return ONLY a JSON array, e.g. [\"triangle\",\"coordinatePlane\"]. No other text."));

        try
        {
            var response = await _openAiClient.GetChatCompletionsAsync(Model, opts);
            var raw = response.Value.Choices.First().Message.Content.Trim();
            raw = Regex.Replace(raw, @"^```[a-z]*\s*|\s*```$", "");
            var arr = JArray.Parse(raw);
            var chosen = arr
                .Select(n => n.Value<string>() ?? "")
                .Where(t => available.Contains(t))
                .Distinct()
                .ToList();
            return chosen.Count > 0 ? chosen : available.Take(4).ToList();
        }
        catch
        {
            return available.Take(4).ToList();
        }
    }

    // ── Phase 2: full lesson with only the selected schemas injected ──────────
    public async Task<string> GenerateLessonAsync(string topic, string gradeBand, string priorContext)
    {
        // Phase 1 — pick sketch types
        var sketchTypes = await PlanLessonAsync(topic, gradeBand);
        var sketchList  = string.Join(", ", sketchTypes);

        // Build selective schema block (only chosen types)
        var schemaBlock = string.Join("\n",
            sketchTypes.Select(t => _schema.TryGetValue(t, out var s) ? s : ""));

        string systemPrompt =
            "You are a specialist mathematics teacher for Classes 1-10. "
            + "You teach exclusively through structured diagrams, step-by-step reasoning, and interactive checkpoints. "
            + "You produce JSON lesson transcripts only. "
            + "You never explain passively — every lesson builds a worked example with the student, one reasoning step at a time.";

        if (!string.IsNullOrEmpty(priorContext))
        {
            systemPrompt +=
                "\n\n[Prior learning context for this student]\n" + priorContext
                + "\nBuild on what the student already knows. "
                + "Briefly acknowledge prior knowledge at the start if relevant. "
                + "Do not force a connection if unrelated.";
        }

        string userMessage =
            "Generate a math lesson transcript for the topic: " + topic + "\n"
            + "Grade band: " + (string.IsNullOrEmpty(gradeBand) ? "determine from topic" : gradeBand) + "\n\n"
            + "=== AVAILABLE SKETCH TYPES ===\n"
            + "Only use these sketchType values: " + sketchList + "\n"
            + "Never use any other sketchType. Never generate React or SVG code.\n\n"
            + "=== DATA SCHEMAS ===\n"
            + schemaBlock + "\n\n"
            + LessonRules;

        var opts = new ChatCompletionsOptions { Temperature = 0.001f, MaxTokens = 5000 };
        opts.Messages.Add(new ChatMessage(ChatRole.System, systemPrompt));
        opts.Messages.Add(new ChatMessage(ChatRole.User, userMessage));

        var response = await _openAiClient.GetChatCompletionsAsync(Model, opts);
        return response.Value.Choices.First().Message.Content;
    }

    // ── Phase 3: enrich sketchAvatar slides with pre-generated sketch images ──
    public async Task<string> GenerateLessonWithSketchesAsync(string topic, string gradeBand, string priorContext)
    {
        var rawJson = await GenerateLessonAsync(topic, gradeBand, priorContext);
        var stripped = Regex.Replace(rawJson.Trim(), @"^```[a-z]*\s*|\s*```$", "");

        // Use Newtonsoft JArray — handles LLM-generated duplicate keys (last-wins) without throwing
        JArray arr;
        try { arr = JArray.Parse(stripped); }
        catch { return rawJson; }

        var sketchSlides = arr
            .OfType<JObject>()
            .Where(s => s["module"]?.Value<string>() == "sketchAvatar"
                     && !string.IsNullOrWhiteSpace(s["sketchDescription"]?.Value<string>()))
            .ToList();

        await Task.WhenAll(sketchSlides.Select(async slide =>
        {
            var desc = slide["sketchDescription"]!.Value<string>()!;
            var url  = await GenerateSketchAsync(desc);
            if (!string.IsNullOrEmpty(url))
                slide["sketchUrl"] = url;
        }));

        return arr.ToString(Formatting.None);
    }

    private async Task<string> GenerateSketchAsync(string description)
    {
        if (string.IsNullOrEmpty(_falAiKey)) return "";
        try
        {
            using var http = new HttpClient();
            http.DefaultRequestHeaders.Add("Authorization", $"Key {_falAiKey}");
            var prompt = $"Pencil sketch with soft watercolor wash, educational illustration for children, clean simple lines, warm colours, no text, no labels, no numbers, no symbols. {description}";
            var body   = System.Text.Json.JsonSerializer.Serialize(new { prompt, image_size = "landscape_16_9", num_images = 1 });
            var resp   = await http.PostAsync(FalEndpoint, new StringContent(body, Encoding.UTF8, "application/json"));
            if (!resp.IsSuccessStatusCode) return "";
            var doc = System.Text.Json.JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            return doc.RootElement.GetProperty("images")[0].GetProperty("url").GetString() ?? "";
        }
        catch { return ""; }
    }
}
