// MIT License
//
// Copyright (c) 2026 Quantrosoft
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
// documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
// rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit
// persons to whom the Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
// Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
// WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
// COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
// OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;

namespace WfoCore
{
    /// <summary>[OOS-PROVENANCE 11.11.2026] One seen interval of a decision behind a config: [FromUtc, ToUtc) of the data of
    /// <see cref="Symbols"/> from <see cref="DataSource"/>.</summary>
    public sealed class ProvenanceSeen
    {
        public DateTime FromUtc { get; set; }
        public DateTime ToUtc { get; set; }
        public string[] Symbols { get; set; } = new string[0];
        public string DataSource { get; set; } = "";
        public string DecidedBy { get; set; } = "";
    }

    /// <summary>[OOS-PROVENANCE] What one config of a run has seen, and by which rule that was found.</summary>
    public sealed class ConfigProvenance
    {
        /// <summary>The config file.</summary>
        public string ConfigPath { get; set; } = "";
        /// <summary>SHA-256 of the config's bytes (lower-case hex).</summary>
        public string Sha256 { get; set; } = "";
        /// <summary>"sidecar &lt;file&gt;", "git &lt;commit&gt; &lt;committer date&gt;" or "unknown (&lt;why&gt;)" (a host prints
        /// the rule used for every config).</summary>
        public string Rule { get; set; } = "";
        /// <summary>The seen intervals (the union over every decision; "unknown" = one interval over all time).</summary>
        public List<ProvenanceSeen> Seen { get; set; } = new List<ProvenanceSeen>();
        /// <summary>bot.name of the sidecar (null without one).</summary>
        public string? BotName { get; set; }
        /// <summary>bot.tuple of the sidecar: repository -&gt; commit (empty without one).</summary>
        public Dictionary<string, string> BotTuple { get; set; } = new Dictionary<string, string>();
    }

    /// <summary>
    /// [OOS-PROVENANCE 11.11.2026] Reads the provenance sidecar of a config (format 1): an evaluation that counts only
    /// out-of-sample results has to know which data every decision behind a config has seen. In WfoCore because every host
    /// that splits its reports into seen and unseen time can reference it and System.Text.Json is there for net48 and net6.0;
    /// the split itself is the host's.
    /// - Sidecar &lt;config file name&gt;.provenance.json: every field of format 1 is required; a malformed file, a missing field, an
    ///   interval with toUtc &lt;= fromUtc or not in UTC ("Z"), a decision without seen, another file name or a SHA-256 that is not
    ///   the config's bytes stops with the file and the field named.
    /// - Without a sidecar: a config in git, unchanged in the working tree, has seen all data before the committer date
    ///   of the last commit that changed it (git log -1 --format=%cI -- &lt;file&gt;); not in git, or changed since that commit:
    ///   "unknown" = everything seen (a forward rule would need the record of the first run with the config's SHA-256,
    ///   which no engine keeps yet - so such a config has no OOS time).
    /// The file date is never used: a file time is no evidence of what a file has seen.
    /// </summary>
    public static class Provenance
    {
        /// <summary>The sidecar format this reader knows.</summary>
        public const int Format = 1;

        /// <summary>The sidecar of <paramref name="configPath"/>: the config's full file name + ".provenance.json".</summary>
        public static string SidecarPath(string configPath) => configPath + ".provenance.json";

        /// <summary>SHA-256 of a file's bytes, lower-case hex.</summary>
        public static string Sha256OfFile(string path)
        {
            using (var sha = SHA256.Create())
            using (var f = File.OpenRead(path))
                return string.Concat(sha.ComputeHash(f).Select(b => b.ToString("x2", CultureInfo.InvariantCulture)));
        }

        /// <summary>The provenance of one config (sidecar, else the git rule, else unknown).</summary>
        public static ConfigProvenance Load(string configPath)
        {
            string full = Path.GetFullPath(configPath);
            if (!File.Exists(full))
                throw new FileNotFoundException("[OOS-PROVENANCE] config not found: " + full, full);
            var p = new ConfigProvenance { ConfigPath = full, Sha256 = Sha256OfFile(full) };
            string sidecar = SidecarPath(full);
            if (File.Exists(sidecar))
            {
                ReadSidecar(sidecar, p);
                return p;
            }
            GitRule(full, p);
            return p;
        }

        private static InvalidDataException Bad(string file, string field, string why) =>
            new InvalidDataException("[OOS-PROVENANCE] " + file + ": " + field + " " + why);

        private static JsonElement Req(JsonElement o, string name, JsonValueKind kind, string file, string path)
        {
            if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty(name, out JsonElement v))
                throw Bad(file, path + name, "is missing");
            if (v.ValueKind != kind)
                throw Bad(file, path + name, "is " + v.ValueKind + ", expected " + kind);
            return v;
        }

        private static string ReqString(JsonElement o, string name, string file, string path)
        {
            string s = Req(o, name, JsonValueKind.String, file, path).GetString() ?? "";
            if (string.IsNullOrWhiteSpace(s))
                throw Bad(file, path + name, "is empty");
            return s;
        }

        private static DateTime ReqUtc(JsonElement o, string name, string file, string path)
        {
            string s = ReqString(o, name, file, path);
            if (!s.EndsWith("Z", StringComparison.Ordinal)
                || !DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTime t)
                || t.Kind != DateTimeKind.Utc)
                throw Bad(file, path + name, "\"" + s + "\" is no UTC time with Z");
            return t;
        }

        private static void ReadSidecar(string sidecar, ConfigProvenance p)
        {
            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(File.ReadAllBytes(sidecar));
            }
            catch (JsonException ex)
            {
                throw Bad(sidecar, "the file", "is no JSON: " + ex.Message);
            }
            using (doc)
            {
                JsonElement root = doc.RootElement;
                if (!Req(root, "format", JsonValueKind.Number, sidecar, "").TryGetInt32(out int format) || format != Format)
                    throw Bad(sidecar, "format", "is " + format + ", this reader knows " + Format);
                JsonElement config = Req(root, "config", JsonValueKind.Object, sidecar, "");
                string file = ReqString(config, "file", sidecar, "config.");
                if (!string.Equals(file, Path.GetFileName(p.ConfigPath), StringComparison.OrdinalIgnoreCase))
                    throw Bad(sidecar, "config.file", "\"" + file + "\" is not the config next to it (" + Path.GetFileName(p.ConfigPath) + ")");
                string sha = ReqString(config, "sha256", sidecar, "config.");
                if (!string.Equals(sha, p.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw Bad(sidecar, "config.sha256", sha + " is not the config's bytes (" + p.Sha256 + ") - the sidecar describes another file");
                JsonElement bot = Req(root, "bot", JsonValueKind.Object, sidecar, "");
                p.BotName = ReqString(bot, "name", sidecar, "bot.");
                foreach (JsonProperty r in Req(bot, "tuple", JsonValueKind.Object, sidecar, "bot.").EnumerateObject())
                {
                    if (r.Value.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(r.Value.GetString()))
                        throw Bad(sidecar, "bot.tuple." + r.Name, "is no commit");
                    p.BotTuple[r.Name] = r.Value.GetString() ?? "";
                }
                JsonElement decisions = Req(root, "decisions", JsonValueKind.Array, sidecar, "");
                if (decisions.GetArrayLength() == 0)
                    throw Bad(sidecar, "decisions", "is empty");
                int d = 0;
                foreach (JsonElement dec in decisions.EnumerateArray())
                {
                    string dp = "decisions[" + d + "].";
                    string by = ReqString(dec, "decidedBy", sidecar, dp);
                    ReqString(dec, "procedure", sidecar, dp);
                    ReqUtc(dec, "decidedUtc", sidecar, dp);
                    foreach (JsonElement run in Req(dec, "sourceRuns", JsonValueKind.Array, sidecar, dp).EnumerateArray())
                        if (run.ValueKind != JsonValueKind.String)
                            throw Bad(sidecar, dp + "sourceRuns", "holds a " + run.ValueKind + ", expected strings");
                    JsonElement seen = Req(dec, "seen", JsonValueKind.Array, sidecar, dp);
                    if (seen.GetArrayLength() == 0)
                        throw Bad(sidecar, dp + "seen", "is empty - a decision without seen data");
                    int s = 0;
                    foreach (JsonElement iv in seen.EnumerateArray())
                    {
                        string sp = dp + "seen[" + s + "].";
                        DateTime from = ReqUtc(iv, "fromUtc", sidecar, sp);
                        DateTime to = ReqUtc(iv, "toUtc", sidecar, sp);
                        if (to <= from)
                            throw Bad(sidecar, sp + "toUtc", "is not after fromUtc");
                        var symbols = new List<string>();
                        foreach (JsonElement sym in Req(iv, "symbols", JsonValueKind.Array, sidecar, sp).EnumerateArray())
                        {
                            if (sym.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(sym.GetString()))
                                throw Bad(sidecar, sp + "symbols", "holds an empty or non-string entry");
                            symbols.Add(sym.GetString() ?? "");
                        }
                        if (symbols.Count == 0)
                            throw Bad(sidecar, sp + "symbols", "is empty");
                        p.Seen.Add(new ProvenanceSeen
                        {
                            FromUtc = from, ToUtc = to, Symbols = symbols.ToArray(),
                            DataSource = ReqString(iv, "dataSource", sidecar, sp), DecidedBy = by,
                        });
                        s++;
                    }
                    d++;
                }
                p.Rule = "sidecar " + sidecar;
            }
        }

        /// <summary>
        /// [OOS-PROVENANCE] The bot code for the "strict" reading (all history before the commit date of
        /// every repository of the bot tuple is seen): the git repository at <paramref name="repoDir"/> and its submodules,
        /// recursively; seen = before the latest committer date of their HEADs. Not a git repository, or a working tree with
        /// changes (the code that runs is in no commit): "unknown" = everything seen.
        /// </summary>
        public static ConfigProvenance LoadCode(string repoDir)
        {
            string full = Path.GetFullPath(repoDir);
            var p = new ConfigProvenance { ConfigPath = full, Sha256 = "" };
            string? head = Git(full, "log -1 --format=%H%x20%cI");
            if (head == null)
            {
                Unknown(p, "code: not a git repository");
                return p;
            }
            string? dirty = Git(full, "status --porcelain --ignore-submodules=none");
            if (dirty == null || dirty.Length > 0)
            {
                Unknown(p, "code: the working tree has changes");
                return p;
            }
            var lines = new List<string> { head };
            string? subs = Git(full, "submodule foreach --quiet --recursive \"git log -1 --format=%H%x20%cI\"");
            if (subs == null)
            {
                Unknown(p, "code: git submodule foreach failed");
                return p;
            }
            lines.AddRange(subs.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries));
            DateTime latest = DateTime.MinValue;
            string latestCommit = "";
            foreach (string ln in lines)
            {
                string[] parts = ln.Trim().Split(' ');
                if (parts.Length != 2 || !DateTimeOffset.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset d))
                {
                    Unknown(p, "code: git log gave \"" + ln + "\"");
                    return p;
                }
                if (d.UtcDateTime > latest)
                {
                    latest = d.UtcDateTime;
                    latestCommit = parts[0];
                }
            }
            p.Rule = "code git " + latestCommit.Substring(0, Math.Min(12, latestCommit.Length)) + " "
                + latest.ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture) + " (latest of " + lines.Count + " repositories)";
            p.Seen.Add(new ProvenanceSeen
            {
                FromUtc = DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc), ToUtc = DateTime.SpecifyKind(latest, DateTimeKind.Utc),
                Symbols = new[] { "*" }, DataSource = "*", DecidedBy = "code " + latestCommit,
            });
            return p;
        }

        /// <summary>Runs git in <paramref name="dir"/>; null when git is not found or exits non-zero.</summary>
        private static string? Git(string dir, string args)
        {
            try
            {
                var psi = new ProcessStartInfo("git", "-C \"" + dir + "\" " + args)
                {
                    UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
                };
                using (var proc = Process.Start(psi))
                {
                    if (proc == null)
                        return null;
                    string output = proc.StandardOutput.ReadToEnd();
                    proc.StandardError.ReadToEnd();
                    proc.WaitForExit();
                    return proc.ExitCode == 0 ? output.Trim() : null;
                }
            }
            catch (System.ComponentModel.Win32Exception)
            {
                return null;
            }
        }

        /// <summary>[OOS-PROVENANCE] An input of the run whose seen data nobody recorded (e.g. parameter values given on the
        /// command line without a provenance file): "unknown" = everything seen.</summary>
        public static ConfigProvenance Unknown(string what, string why)
        {
            var p = new ConfigProvenance { ConfigPath = what, Sha256 = "" };
            Unknown(p, why);
            return p;
        }

        private static void Unknown(ConfigProvenance p, string why)
        {
            p.Rule = "unknown (" + why + ")";
            p.Seen.Add(new ProvenanceSeen
            {
                FromUtc = DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc),
                ToUtc = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc),
                Symbols = new[] { "*" }, DataSource = "*", DecidedBy = "unknown",
            });
        }

        private static void GitRule(string full, ConfigProvenance p)
        {
            string dir = Path.GetDirectoryName(full) ?? ".", name = Path.GetFileName(full);
            if (Git(dir, "ls-files --error-unmatch -- \"" + name + "\"") == null)
            {
                Unknown(p, "no sidecar, not in git");
                return;
            }
            string? status = Git(dir, "status --porcelain -- \"" + name + "\"");
            if (status == null || status.Length > 0)
            {
                Unknown(p, "no sidecar, changed since its last commit");
                return;
            }
            string? log = Git(dir, "log -1 --format=%H%x20%cI -- \"" + name + "\"");
            string[] parts = log == null ? new string[0] : log.Split(' ');
            if (parts.Length != 2 || !DateTimeOffset.TryParse(parts[1], CultureInfo.InvariantCulture, DateTimeStyles.None, out DateTimeOffset date))
            {
                Unknown(p, "no sidecar, git log gave \"" + log + "\"");
                return;
            }
            p.Rule = "git " + parts[0].Substring(0, Math.Min(12, parts[0].Length)) + " " + date.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss'Z'", CultureInfo.InvariantCulture);
            p.Seen.Add(new ProvenanceSeen
            {
                FromUtc = DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc), ToUtc = date.UtcDateTime,
                Symbols = new[] { "*" }, DataSource = "*", DecidedBy = "git " + parts[0],
            });
        }
    }
}
