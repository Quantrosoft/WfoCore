// MIT License
//
// Copyright (c) 2025 Quantrosoft Pte. Ltd.
//
// Permission is hereby granted, free of charge, to any person obtaining a copy
// of this software and associated documentation files (the "Software"), to deal
// in the Software without restriction, including without limitation the rights
// to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
// copies of the Software, and to permit persons to whom the Software is
// furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all
// copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
// IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
// FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
// AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
// LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
// OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
// SOFTWARE.

using System.Collections.Generic;
using System.Text;

namespace WfoCore
{
    // Standard Windows argv quoting (as the C runtime / CommandLineToArgvW parses it),
    // so a child re-reads exactly these tokens. net48 has no
    // ProcessStartInfo.ArgumentList, so callers build ProcessStartInfo.Arguments with
    // this helper on every target framework.
    public static class ArgvQuoting
    {
        public static string ToCommandLine(IEnumerable<string> args)
        {
            var sb = new StringBuilder();
            foreach (string arg in args)
            {
                if (sb.Length > 0) sb.Append(' ');
                AppendArgument(sb, arg);
            }
            return sb.ToString();
        }

        private static void AppendArgument(StringBuilder sb, string arg)
        {
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0)
            {
                sb.Append(arg);
                return;
            }
            sb.Append('"');
            int idx = 0;
            while (idx < arg.Length)
            {
                char c = arg[idx++];
                if (c == '\\')
                {
                    int n = 1;
                    while (idx < arg.Length && arg[idx] == '\\') { idx++; n++; }
                    if (idx == arg.Length) { sb.Append('\\', n * 2); }
                    else if (arg[idx] == '"') { sb.Append('\\', n * 2 + 1); sb.Append('"'); idx++; }
                    else { sb.Append('\\', n); }
                }
                else if (c == '"') { sb.Append('\\'); sb.Append('"'); }
                else { sb.Append(c); }
            }
            sb.Append('"');
        }
    }
}
