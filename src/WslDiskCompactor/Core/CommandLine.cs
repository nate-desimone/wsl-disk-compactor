// Copyright (c) 2026 Intel Corporation
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace WslDiskCompactor.Core
{
    internal static class CommandLine
    {
        public static string Join(IEnumerable<string> args)
        {
            return string.Join(" ", args.Select(Quote));
        }

        // Inverse of CommandLineToArgvW: backslashes only matter in front of a quote.
        public static string Quote(string arg)
        {
            if (arg == null)
            {
                throw new ArgumentNullException("arg");
            }
            if (arg.Length > 0 && arg.IndexOfAny(new[] { ' ', '\t', '\n', '\v', '"' }) < 0)
            {
                return arg;
            }

            StringBuilder quoted = new StringBuilder("\"");
            int backslashes = 0;
            foreach (char c in arg)
            {
                if (c == '\\')
                {
                    backslashes++;
                }
                else if (c == '"')
                {
                    quoted.Append('\\', (backslashes * 2) + 1).Append('"');
                    backslashes = 0;
                }
                else
                {
                    quoted.Append('\\', backslashes).Append(c);
                    backslashes = 0;
                }
            }
            return quoted.Append('\\', backslashes * 2).Append('"').ToString();
        }
    }
}
