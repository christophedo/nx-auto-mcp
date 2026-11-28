using System;
using Newtonsoft.Json.Linq;
using NXOpen;
using NXOpen.Features;
using NXOpen.Features.SheetMetal;
using NxMcpPlugin.Tools.Surface;

namespace NxMcpPlugin.Tools.SheetMetal
{
    // NX2412 (NXOpen.dll metadata 2026-11-28): the previous implementation called methods that do not
    // exist on SheetmetalManager / the sheet metal builders (CreateContourFlangeBuilder, CreateBendBuilder,
    // SetSketch, SetSweepSide, SetThicknessSide, SetBendRadius, ShowFlatPattern, HideFlatPattern). Every
    // call either failed or was swallowed by try/catch, and thickness / bend radius were never applied.
    // Real API: Create*FeatureBuilder(null), profile in builder.Section, values through Expressions
    // (GetThickness(), GetSweepDistance(), BendOptions.BendRadius) and string setters (SetBendAngle).
    internal static class SheetMetalHelper
    {
        /// <summary>
        /// Sheet metal builders start with a NULL Section (journal probe 2026-11-28): create one,
        /// fill it with the sketch curves and assign it (builder.Section = section).
        /// </summary>
        public static Section SectionFromSketch(Part part, string sketchName)
        {
            Section section = part.Sections.CreateSection(0.0095, 0.01, 0.5);
            return SectionHelper.FillBuilderSection(section, part, sketchName) ? section : null;
        }

        /// <summary>Planar face that contains the midpoint of the first curve of the sketch.</summary>
        public static Face FaceUnderSketch(Part part, string sketchName)
        {
            NXOpen.Sketch sk = null;
            foreach (NXOpen.Sketch s in part.Sketches) if (s.Name == sketchName) { sk = s; break; }
            if (sk == null) return null;
            NXOpen.UF.UFSession uf = NXOpen.UF.UFSession.GetUFSession();
            foreach (NXObject g in sk.GetAllGeometry())
            {
                NXOpen.Curve c = g as NXOpen.Curve;
                if (c == null) continue;
                double[] mid = new double[3], tan = new double[3], pn = new double[3], bn = new double[3];
                double tor, rad;
                uf.Modl.AskCurveProps(c.Tag, 0.5, mid, tan, pn, bn, out tor, out rad);
                foreach (Body b in part.Bodies)
                {
                    if (!b.IsSolidBody) continue;
                    foreach (Face f in b.GetFaces())
                    {
                        if (f.SolidFaceType != Face.FaceType.Planar) continue;
                        int st;
                        uf.Modl.AskPointContainment(mid, f.Tag, out st);
                        if (st == 1 || st == 3) return f;
                    }
                }
                break;
            }
            return null;
        }

        public static void SetBendRadius(BendOptions options, double radius)
        {
            options.UseGlobalBendRadius = false;
            options.BendRadius.RightHandSide = ToolHelpers.Expr(radius);
        }

        public static string FeatureId(Feature f)
        {
            return f != null ? f.JournalIdentifier : "";
        }
    }

    /// <summary>
    /// Contour flange (base sheet metal feature) from an open sketch profile.
    /// Parameters: sketch_name (required), thickness (default 1), bend_radius (default = thickness),
    /// width (sweep distance, default 50).
    /// </summary>
    public class ContourFlangeTool : IToolHandler
    {
        public string Name { get { return "nx_sheet_metal_flange"; } }
        public string Description { get { return "Create sheet metal contour flange from a sketch profile. sketch_name, thickness, bend_radius, width."; } }
        public JObject Execute(dynamic session, JObject p)
        {
            try
            {
                dynamic wp = session.Parts.Work;
                if (wp == null) return ToolResult.Fail("No work part.").ToJson();
                string sketchName = p.Value<string>("sketch_name") ?? "";
                if (string.IsNullOrEmpty(sketchName)) return ToolResult.Fail("sketch_name is required (profile sketch).").ToJson();
                double thickness = ToolHelpers.GetDouble(p, "thickness", 1.0);
                double bendRadius = ToolHelpers.GetDouble(p, "bend_radius", thickness);
                double width = ToolHelpers.GetDouble(p, "width", 50.0);
                if (thickness <= 0 || bendRadius <= 0 || width <= 0)
                    return ToolResult.Fail("thickness, bend_radius and width must be positive.").ToJson();

                Part part = (Part)wp;
                ContourFlangeBuilder builder = part.Features.SheetmetalManager.CreateContourFlangeFeatureBuilder(null);
                Feature feature;
                try
                {
                    Section profile = SheetMetalHelper.SectionFromSketch(part, sketchName);
                    if (profile == null)
                        return ToolResult.Fail("Could not use sketch '" + sketchName + "' as flange profile.").ToJson();
                    builder.Section = profile;
                    builder.GetThickness().RightHandSide = ToolHelpers.Expr(thickness);
                    builder.GetSweepDistance().RightHandSide = ToolHelpers.Expr(width);
                    SheetMetalHelper.SetBendRadius(builder.BendOptions, bendRadius);
                    feature = builder.CommitFeature();
                }
                finally
                {
                    builder.Destroy();
                }

                var data = new JObject();
                data.Add("feature", SheetMetalHelper.FeatureId(feature));
                data.Add("thickness", thickness);
                data.Add("bend_radius", bendRadius);
                data.Add("width", width);
                return ToolResult.Ok(string.Format("Contour flange {0}: t={1} r={2} width={3}.",
                    SheetMetalHelper.FeatureId(feature), thickness, bendRadius, width), data).ToJson();
            }
            catch (Exception ex) { return ToolResult.Fail("nx_sheet_metal_flange: " + ex.Message).ToJson(); }
        }
    }

    /// <summary>
    /// Flat pattern feature. action: create (default). Optional face_tag = upward face; default = the
    /// largest planar face of the first sheet metal body. show/hide are not available through NXOpen.
    /// </summary>
    public class FlatPatternTool : IToolHandler
    {
        public string Name { get { return "nx_sheet_metal_flat"; } }
        public string Description { get { return "Create a flat pattern of the sheet metal body. action: create; face_tag (optional upward face)."; } }
        public JObject Execute(dynamic session, JObject p)
        {
            try
            {
                dynamic wp = session.Parts.Work;
                if (wp == null) return ToolResult.Fail("No work part.").ToJson();
                string action = (p.Value<string>("action") ?? "create").Trim().ToLowerInvariant();
                if (action != "create")
                    return ToolResult.Fail("action '" + action + "' is not supported: NXOpen has no show/hide flat pattern call. Use action 'create'.").ToJson();

                Part part = (Part)wp;
                SheetmetalManager mgr = part.Features.SheetmetalManager;

                Face upward = null;
                int faceTag = ToolHelpers.GetInt(p, "face_tag", 0);
                if (faceTag > 0)
                {
                    upward = ToolHelpers.FindFaceByTag(part, faceTag) as Face;
                    if (upward == null) return ToolResult.Fail("face_tag " + faceTag + " not found.").ToJson();
                }
                else
                {
                    double best = -1;
                    foreach (Body b in part.Bodies)
                    {
                        if (!b.IsSolidBody || !mgr.IsSheetmetalBody(b)) continue;
                        foreach (Face f in b.GetFaces())
                        {
                            if (f.SolidFaceType != Face.FaceType.Planar) continue;
                            double area = FaceArea(part, f);
                            if (area > best) { best = area; upward = f; }
                        }
                        break;
                    }
                    if (upward == null) return ToolResult.Fail("No sheet metal body found in the work part.").ToJson();
                }

                // X orientation edge is mandatory ("Select a valid X-axis orientation edge"):
                // longest straight edge of the upward face.
                Edge xEdge = null; double longest = -1;
                foreach (Edge e in upward.GetEdges())
                {
                    if (e.SolidEdgeType != Edge.EdgeType.Linear) continue;
                    double len = e.GetLength();
                    if (len > longest) { longest = len; xEdge = e; }
                }
                if (xEdge == null) return ToolResult.Fail("The upward face has no straight edge to orient the flat pattern X axis.").ToJson();

                FlatPatternBuilder builder = mgr.CreateFlatPatternBuilder(null);
                Feature feature;
                try
                {
                    builder.UpwardFace.Value = upward;
                    builder.XAxisEdge.Value = xEdge;
                    feature = builder.CommitFeature();
                }
                finally
                {
                    builder.Destroy();
                }

                var data = new JObject();
                data.Add("action", action);
                data.Add("feature", SheetMetalHelper.FeatureId(feature));
                data.Add("upward_face", (long)upward.Tag);
                return ToolResult.Ok("Flat pattern created: " + SheetMetalHelper.FeatureId(feature) + ".", data).ToJson();
            }
            catch (Exception ex) { return ToolResult.Fail("nx_sheet_metal_flat: " + ex.Message).ToJson(); }
        }

        private static double FaceArea(Part part, Face f)
        {
            Unit area = part.UnitCollection.FindObject("SquareMilliMeter");
            Unit len = part.UnitCollection.FindObject("MilliMeter");
            MeasureFaces mf = part.MeasureManager.NewFaceProperties(area, len, 0.99, new Face[] { f });
            double a = mf.Area;
            mf.Dispose();
            return a;
        }
    }

    /// <summary>
    /// Bend along a bend-line sketch drawn on a planar face of the sheet metal body.
    /// Parameters: sketch_name (required, bend line), bend_radius (optional, default = global), angle (default 90),
    /// face_tag (optional target face; default = the planar face under the bend line).
    /// </summary>
    public class SheetMetalBendTool : IToolHandler
    {
        public string Name { get { return "nx_sheet_metal_bend"; } }
        public string Description { get { return "Bend sheet metal along a bend-line sketch. sketch_name, bend_radius, angle, face_tag (optional)."; } }
        public JObject Execute(dynamic session, JObject p)
        {
            try
            {
                dynamic wp = session.Parts.Work;
                if (wp == null) return ToolResult.Fail("No work part.").ToJson();
                string sketchName = p.Value<string>("sketch_name") ?? "";
                if (string.IsNullOrEmpty(sketchName)) return ToolResult.Fail("sketch_name is required (bend line sketch on the sheet metal face).").ToJson();
                double angle = ToolHelpers.GetDouble(p, "angle", 90.0);
                JToken radiusToken = p["bend_radius"];
                bool hasRadius = radiusToken != null && radiusToken.Type != JTokenType.Null;
                double radius = hasRadius ? ToolHelpers.GetDouble(p, "bend_radius", 1.0) : 0.0;
                if (hasRadius && radius <= 0) return ToolResult.Fail("bend_radius must be positive.").ToJson();

                Part part = (Part)wp;
                BendBuilder builder = part.Features.SheetmetalManager.CreateBendFeatureBuilder(null);
                Feature feature;
                try
                {
                    Section bendLine = SheetMetalHelper.SectionFromSketch(part, sketchName);
                    if (bendLine == null)
                        return ToolResult.Fail("Could not use sketch '" + sketchName + "' as bend line.").ToJson();
                    builder.Section = bendLine;
                    // Target face is mandatory ("Bad target face"): face_tag, or the planar face under the bend line
                    Face target = null;
                    int faceTag = ToolHelpers.GetInt(p, "face_tag", 0);
                    if (faceTag > 0) target = ToolHelpers.FindFaceByTag(part, faceTag) as Face;
                    else target = SheetMetalHelper.FaceUnderSketch(part, sketchName);
                    if (target == null)
                        return ToolResult.Fail("No planar sheet metal face under the bend line of '" + sketchName + "'. Draw the line on the face or pass face_tag.").ToJson();
                    builder.TargetFace = target;
                    builder.SetBendAngle(ToolHelpers.Expr(angle));
                    if (hasRadius) SheetMetalHelper.SetBendRadius(builder.BendOptions, radius);
                    feature = builder.CommitFeature();
                }
                finally
                {
                    builder.Destroy();
                }

                var data = new JObject();
                data.Add("feature", SheetMetalHelper.FeatureId(feature));
                data.Add("angle", angle);
                if (hasRadius) data.Add("bend_radius", radius);
                return ToolResult.Ok(string.Format("Bend {0}: angle={1}{2}.", SheetMetalHelper.FeatureId(feature), angle,
                    hasRadius ? " R=" + radius : " (global radius)"), data).ToJson();
            }
            catch (Exception ex) { return ToolResult.Fail("nx_sheet_metal_bend: " + ex.Message).ToJson(); }
        }
    }
}
