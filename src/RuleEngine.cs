using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;

namespace SerialScope
{
    public enum RuleAction { Print, Plot, Both, Drop }

    public struct PlotPoint
    {
        public int Channel;
        public double Value;
        /// <summary>采集时刻（Unix 毫秒，本地时区显示）。0 表示未指定，由波形控件按当前时间补齐。</summary>
        public double T;
        public PlotPoint(int ch, double v) { Channel = ch; Value = v; T = 0; }
        public PlotPoint(int ch, double v, double t) { Channel = ch; Value = v; T = t; }
    }

    public class Rule
    {
        public RuleAction Action;
        public string Pattern;
        public int[] Channels;
        public int[] Groups;
        public Regex Rx;
        public string Error;
        public string Src;

        public Rule(RuleAction action, string pattern, int[] channels, int[] groups, string src)
        {
            Action = action;
            Pattern = pattern;
            Channels = channels ?? new[] { 1 };
            Groups = groups ?? new[] { 1 };
            Src = src;
            Rx = null;
            Error = null;
            if (!string.IsNullOrEmpty(pattern))
            {
                try { Rx = new Regex(pattern, RegexOptions.Compiled); }
                catch (ArgumentException e) { Error = e.Message; }
            }
        }

        public bool Hit(string text)
        {
            if (Rx == null) return string.IsNullOrEmpty(Pattern);
            return Rx.IsMatch(text);
        }

        public void Extract(string text, List<PlotPoint> outPoints)
        {
            if (Rx == null) return;
            Match m = Rx.Match(text);
            if (!m.Success) return;
            int ngroup = m.Groups.Count - 1;
            for (int i = 0; i < Channels.Length; i++)
            {
                int g = i < Groups.Length ? Groups[i] : 1;
                if (g < 1 || g > ngroup) continue;
                double v;
                if (double.TryParse(m.Groups[g].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out v))
                    outPoints.Add(new PlotPoint(Channels[i], v));
            }
        }
    }

    public class RuleError
    {
        public int Line;
        public string Src;
        public string Message;
        public RuleError(int line, string src, string msg) { Line = line; Src = src; Message = msg; }
    }

    public class FrameResult
    {
        public bool Print;
        public bool Dropped;
        public readonly List<PlotPoint> Points = new List<PlotPoint>();
        public void Reset() { Print = false; Dropped = false; Points.Clear(); }
    }

    public static class RuleEngine
    {
        // 只保留 UI 语法提示里写明的四个动作，避免出现"能用但没人知道"的隐藏语法
        static readonly Dictionary<string, RuleAction> Alias = new Dictionary<string, RuleAction>(StringComparer.OrdinalIgnoreCase)
        {
            {"print", RuleAction.Print},
            {"plot", RuleAction.Plot},
            {"both", RuleAction.Both},
            {"drop", RuleAction.Drop},
        };

        public static List<Rule> Parse(string text, out List<RuleError> errors)
        {
            var rules = new List<Rule>();
            errors = new List<RuleError>();
            if (text == null) return rules;

            string[] lines = text.Replace("\r\n", "\n").Split('\n');
            for (int idx = 0; idx < lines.Length; idx++)
            {
                string line = lines[idx].Trim();
                if (line.Length == 0 || line.StartsWith("#")) continue;

                string actionToken, rest;
                int sp = line.IndexOfAny(new[] { ' ', '\t' });
                if (sp < 0) { actionToken = line; rest = ""; }
                else { actionToken = line.Substring(0, sp); rest = line.Substring(sp + 1).Trim(); }

                RuleAction action;
                if (!Alias.TryGetValue(actionToken, out action))
                {
                    action = RuleAction.Print;
                    rest = line;
                }

                int[] channels = new[] { 1 };
                int[] groups = null;
                string pattern = rest;

                if (action == RuleAction.Plot || action == RuleAction.Both)
                {
                    Match m = Regex.Match(pattern, @"^(\d{1,2}(?:\s*,\s*\d{1,2})*)\s*(.*)$");
                    if (m.Success)
                    {
                        string[] parts = m.Groups[1].Value.Split(',');
                        channels = new int[parts.Length];
                        for (int i = 0; i < parts.Length; i++)
                        {
                            int c;
                            int.TryParse(parts[i].Trim(), out c);
                            channels[i] = Math.Max(1, Math.Min(32, c));
                        }
                        pattern = m.Groups[2].Value.Trim();
                    }
                }

                Match mg = Regex.Match(pattern, @"^(?:[gG](\d{1,2}(?:\s*,\s*\d{1,2})*))[\s]+(.*)$");
                if (mg.Success)
                {
                    string[] parts = mg.Groups[1].Value.Split(',');
                    groups = new int[parts.Length];
                    for (int i = 0; i < parts.Length; i++)
                        int.TryParse(parts[i].Trim(), out groups[i]);
                    pattern = mg.Groups[2].Value.Trim();
                }

                if (groups == null)
                {
                    groups = new int[channels.Length];
                    for (int i = 0; i < channels.Length; i++) groups[i] = i + 1;
                }
                if (groups.Length != channels.Length)
                {
                    int[] g2 = new int[channels.Length];
                    for (int i = 0; i < channels.Length; i++) g2[i] = groups[i % groups.Length];
                    groups = g2;
                }

                var rule = new Rule(action, pattern, channels, groups, line);
                if (rule.Error != null) errors.Add(new RuleError(idx + 1, line, rule.Error));
                rules.Add(rule);
            }
            return rules;
        }

        public static void Apply(List<Rule> rules, string text, FrameResult result)
        {
            result.Reset();
            if (rules == null) return;
            foreach (var r in rules)
            {
                if (!r.Hit(text)) continue;
                switch (r.Action)
                {
                    case RuleAction.Drop:
                        result.Print = false;
                        result.Points.Clear();
                        result.Dropped = true;
                        return;
                    case RuleAction.Print:
                        result.Print = true;
                        break;
                    case RuleAction.Plot:
                        r.Extract(text, result.Points);
                        break;
                    case RuleAction.Both:
                        result.Print = true;
                        r.Extract(text, result.Points);
                        break;
                }
            }
        }
    }
}
