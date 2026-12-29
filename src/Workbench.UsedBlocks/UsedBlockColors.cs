using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml;

namespace Workbench.UsedBlocks
{
    internal static class UsedBlockColorLogic
    {
        internal static readonly string[] Palette = new string[]
        {
            "DDF4E7", "BBDDFB", "FFD49E", "DAC4F5", "FFF293", "F6BBCD",
            "9DDDD8", "C6DB95", "F3B596", "BAC3ED", "EDBAEA", "D8CAB4",
            "75BFFF", "ED91A5", "80C59D", "C797E4", "FAC56B", "86CADA",
            "B5B590", "DDAC85"
        };

        private static readonly string[] ThemeSlots = new string[]
        {
            "lt1", "dk1", "lt2", "dk2", "accent1", "accent2", "accent3",
            "accent4", "accent5", "accent6", "hlink", "folHlink"
        };

        private static readonly string[] Indexed = (
            "000000 FFFFFF FF0000 00FF00 0000FF FFFF00 FF00FF 00FFFF " +
            "000000 FFFFFF FF0000 00FF00 0000FF FFFF00 FF00FF 00FFFF " +
            "800000 008000 000080 808000 800080 008080 C0C0C0 808080 " +
            "9999FF 993366 FFFFCC CCFFFF 660066 FF8080 0066CC CCCCFF " +
            "000080 FF00FF FFFF00 00FFFF 800080 800000 008080 0000FF " +
            "00CCFF CCFFFF CCFFCC FFFF99 99CCFF FF99CC CC99FF FFCC99 " +
            "3366FF 33CCCC 99CC00 FFCC00 FF9900 FF6600 666699 969696 " +
            "003366 339966 003300 333300 993300 993366 333399 333333"
        ).Split(new char[] { ' ', '\r', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries);

        private static readonly Regex HexColorRegex = new Regex("^(?:[0-9a-fA-F]{2})?[0-9a-fA-F]{6}$", RegexOptions.CultureInvariant);
        private static readonly Regex DecimalKeyRegex = new Regex("^[0-9]+$", RegexOptions.CultureInvariant);

        private static void RgbChannels(string rgb, out int r, out int g, out int b)
        {
            r = int.Parse(rgb.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            g = int.Parse(rgb.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            b = int.Parse(rgb.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
        }

        private static string ResolvedColor(XmlElement node, string[] theme, string[] indexed)
        {
            string rgb = node.GetAttribute("rgb");
            string key = node.GetAttribute("theme");
            int index;
            if (key != null && DecimalKeyRegex.IsMatch(key) &&
                int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out index) && index < theme.Length)
            {
                rgb = theme[index];
            }
            key = node.GetAttribute("indexed");
            if (key != null && DecimalKeyRegex.IsMatch(key) &&
                int.TryParse(key, NumberStyles.None, CultureInfo.InvariantCulture, out index) && index < indexed.Length)
            {
                rgb = indexed[index];
            }
            if (string.IsNullOrEmpty(rgb) || !HexColorRegex.IsMatch(rgb)) { return null; }
            rgb = rgb.Substring(rgb.Length - 6).ToUpperInvariant();

            double tint = 0.0;
            string tintText = node.GetAttribute("tint");
            if (tintText.Length > 0)
            {
                if (!double.TryParse(tintText, NumberStyles.Float, CultureInfo.InvariantCulture, out tint))
                {
                    throw new FormatException("无效的 tint 数值");
                }
            }
            if (tint == 0.0) { return rgb; }

            double h, l, s;
            RgbToHls(double.Parse(rgb.Substring(0, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0,
                     double.Parse(rgb.Substring(2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0,
                     double.Parse(rgb.Substring(4, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) / 255.0,
                     out h, out l, out s);
            double light = tint < 0 ? l * (1.0 + tint) : l + (1.0 - l) * tint;
            double r2, g2, b2;
            HlsToRgb(h, light, s, out r2, out g2, out b2);
            int ri = (int)Math.Round(r2 * 255.0, MidpointRounding.ToEven);
            int gi = (int)Math.Round(g2 * 255.0, MidpointRounding.ToEven);
            int bi = (int)Math.Round(b2 * 255.0, MidpointRounding.ToEven);
            ri = Math.Max(0, Math.Min(255, ri));
            gi = Math.Max(0, Math.Min(255, gi));
            bi = Math.Max(0, Math.Min(255, bi));
            return string.Format(CultureInfo.InvariantCulture, "{0:X2}{1:X2}{2:X2}", ri, gi, bi);
        }

        private static void RgbToHls(double r, double g, double b, out double h, out double l, out double s)
        {
            double maxc = Math.Max(r, Math.Max(g, b));
            double minc = Math.Min(r, Math.Min(g, b));
            double sumc = maxc + minc;
            double rangec = maxc - minc;
            l = sumc / 2.0;
            if (minc == maxc)
            {
                h = 0.0;
                s = 0.0;
                return;
            }
            if (l <= 0.5) { s = rangec / sumc; }
            else { s = rangec / (2.0 - maxc - minc); }
            double rc = (maxc - r) / rangec;
            double gc = (maxc - g) / rangec;
            double bc = (maxc - b) / rangec;
            if (r == maxc) { h = bc - gc; }
            else if (g == maxc) { h = 2.0 + rc - bc; }
            else { h = 4.0 + gc - rc; }
            h = Mod(h / 6.0, 1.0);
        }

        private static double Mod(double value, double m)
        {
            double r = value % m;
            return r < 0 ? r + m : r;
        }

        private static void HlsToRgb(double h, double l, double s, out double r, out double g, out double b)
        {
            if (s == 0.0)
            {
                r = g = b = l;
                return;
            }
            double m2 = l <= 0.5 ? l * (1.0 + s) : l + s - l * s;
            double m1 = 2.0 * l - m2;
            r = V(m1, m2, h + 1.0 / 3.0);
            g = V(m1, m2, h);
            b = V(m1, m2, h - 1.0 / 3.0);
        }

        private static double V(double m1, double m2, double hue)
        {
            hue = Mod(hue, 1.0);
            if (hue < 1.0 / 6.0) { return m1 + (m2 - m1) * hue * 6.0; }
            if (hue < 0.5) { return m2; }
            if (hue < 2.0 / 3.0) { return m1 + (m2 - m1) * (2.0 / 3.0 - hue) * 6.0; }
            return m1;
        }

        internal static List<HashSet<string>> StyleColors(XmlElement styles, XmlElement themeRoot)
        {
            List<string> customIndexed = new List<string>();
            XmlElement colors = UblXml.FirstChild(styles, "colors");
            XmlElement indexedColors = UblXml.FirstChild(colors, "indexedColors");
            foreach (XmlElement rgb in UblXml.Children(indexedColors))
            {
                if (rgb.LocalName == "rgbColor") { customIndexed.Add(rgb.GetAttribute("rgb")); }
            }
            string[] indexed = customIndexed.Count > 0 ? customIndexed.ToArray() : Indexed;

            string[] theme = new string[ThemeSlots.Length];
            for (int i = 0; i < theme.Length; i++) { theme[i] = string.Empty; }
            if (themeRoot != null)
            {
                List<XmlElement> schemes = new List<XmlElement>();
                CollectByLocalName(themeRoot, "clrScheme", schemes);
                XmlElement scheme = schemes.Count > 0 ? schemes[0] : null;
                if (scheme != null)
                {
                    for (int i = 0; i < ThemeSlots.Length; i++)
                    {
                        XmlElement slot = UblXml.FirstChild(scheme, ThemeSlots[i]);
                        List<XmlElement> slotChildren = UblXml.Children(slot);
                        if (slot != null && slotChildren.Count > 0)
                        {
                            string lastClr = slotChildren[0].GetAttribute("lastClr");
                            theme[i] = lastClr.Length > 0 ? lastClr : slotChildren[0].GetAttribute("val");
                        }
                    }
                }
            }

            List<HashSet<string>> byFill = new List<HashSet<string>>();
            XmlElement fills = UblXml.FirstChild(styles, "fills");
            foreach (XmlElement fill in UblXml.Children(fills))
            {
                if (fill.LocalName != "fill") { continue; }
                List<XmlElement> nodes = new List<XmlElement>();
                XmlElement gradient = UblXml.FirstChild(fill, "gradientFill");
                foreach (XmlElement stop in UblXml.Children(gradient))
                {
                    if (stop.LocalName != "stop") { continue; }
                    foreach (XmlElement colorNode in UblXml.Children(stop))
                    {
                        if (colorNode.LocalName == "color") { nodes.Add(colorNode); }
                    }
                }
                XmlElement pattern = UblXml.FirstChild(fill, "patternFill");
                if (pattern != null && pattern.GetAttribute("patternType") != "none")
                {
                    foreach (XmlElement fg in UblXml.Children(pattern))
                    {
                        if (fg.LocalName == "fgColor") { nodes.Add(fg); }
                    }
                    if (pattern.GetAttribute("patternType") != "solid")
                    {
                        foreach (XmlElement bg in UblXml.Children(pattern))
                        {
                            if (bg.LocalName == "bgColor") { nodes.Add(bg); }
                        }
                    }
                }
                HashSet<string> colorsForFill = new HashSet<string>(StringComparer.Ordinal);
                foreach (XmlElement n in nodes)
                {
                    string resolved = ResolvedColor(n, theme, indexed);
                    if (resolved != null) { colorsForFill.Add(resolved); }
                }
                byFill.Add(colorsForFill);
            }

            List<XmlElement> bases = new List<XmlElement>();
            XmlElement cellStyleXfs = UblXml.FirstChild(styles, "cellStyleXfs");
            foreach (XmlElement xf in UblXml.Children(cellStyleXfs))
            {
                if (xf.LocalName == "xf") { bases.Add(xf); }
            }
            List<HashSet<string>> byStyle = new List<HashSet<string>>();
            XmlElement cellXfs = UblXml.FirstChild(styles, "cellXfs");
            foreach (XmlElement xf in UblXml.Children(cellXfs))
            {
                if (xf.LocalName != "xf") { continue; }
                bool hasFillId = xf.HasAttribute("fillId");
                string fillIdText = xf.GetAttribute("fillId");
                int baseIndex;
                if (!int.TryParse(xf.GetAttribute("xfId"), NumberStyles.Integer, CultureInfo.InvariantCulture, out baseIndex))
                {
                    baseIndex = xf.HasAttribute("xfId") ? int.Parse(xf.GetAttribute("xfId"), CultureInfo.InvariantCulture) : 0;
                }
                if ((!hasFillId || xf.GetAttribute("applyFill") == "0") && baseIndex >= 0 && baseIndex < bases.Count)
                {
                    fillIdText = bases[baseIndex].GetAttribute("fillId");
                    if (fillIdText.Length == 0) { fillIdText = "0"; }
                }
                int fillIndex = 0;
                if (!string.IsNullOrEmpty(fillIdText))
                {
                    fillIndex = int.Parse(fillIdText, NumberStyles.Integer, CultureInfo.InvariantCulture);
                }
                if (fillIndex < 0 || fillIndex >= byFill.Count)
                {
                    throw new FormatException("填充编号超出样式表范围");
                }
                byStyle.Add(byFill[fillIndex]);
            }
            return byStyle;
        }

        private static void CollectByLocalName(XmlNode root, string localName, List<XmlElement> output)
        {
            if (root == null) { return; }
            foreach (XmlNode child in root.ChildNodes)
            {
                XmlElement el = child as XmlElement;
                if (el == null) { continue; }
                if (el.LocalName == localName) { output.Add(el); }
                CollectByLocalName(el, localName, output);
            }
        }

        internal static IEnumerable<string> BatchColors(IEnumerable<string> usedColors, string lastColor)
        {
            HashSet<string> used = new HashSet<string>(usedColors ?? new string[0], StringComparer.Ordinal);
            List<int[]> otherColors = new List<int[]>();
            HashSet<string> paletteSet = new HashSet<string>(Palette, StringComparer.Ordinal);
            foreach (string c in used)
            {
                if (!paletteSet.Contains(c))
                {
                    int r, g, b;
                    RgbChannels(c, out r, out g, out b);
                    otherColors.Add(new int[] { r, g, b });
                }
            }
            int start = 0;
            for (int i = 0; i < Palette.Length; i++)
            {
                if (string.Equals(Palette[i], lastColor, StringComparison.Ordinal)) { start = i + 1; break; }
            }
            HashSet<string> cycle = new HashSet<string>(StringComparer.Ordinal);
            while (true)
            {
                List<string> ordered = new List<string>();
                for (int i = start; i < Palette.Length; i++) { ordered.Add(Palette[i]); }
                for (int i = 0; i < start; i++) { ordered.Add(Palette[i]); }
                List<string> available = new List<string>();
                foreach (string rgb in ordered) { if (!cycle.Contains(rgb)) { available.Add(rgb); } }
                List<string> fresh = new List<string>();
                foreach (string rgb in available) { if (!used.Contains(rgb)) { fresh.Add(rgb); } }
                string chosen = (fresh.Count > 0 ? fresh : available)[0];
                foreach (string rgb in fresh)
                {
                    int r, g, b;
                    RgbChannels(rgb, out r, out g, out b);
                    bool farEnough = true;
                    foreach (int[] old in otherColors)
                    {
                        int diff = Math.Max(Math.Abs(r - old[0]), Math.Max(Math.Abs(g - old[1]), Math.Abs(b - old[2])));
                        if (diff < 28) { farEnough = false; break; }
                    }
                    if (farEnough) { chosen = rgb; break; }
                }
                used.Add(chosen);
                cycle.Add(chosen);
                if (cycle.Count == Palette.Length) { cycle.Clear(); }
                for (int i = 0; i < Palette.Length; i++)
                {
                    if (string.Equals(Palette[i], chosen, StringComparison.Ordinal)) { start = i + 1; break; }
                }
                yield return "FF" + chosen;
            }
        }
    }
}
