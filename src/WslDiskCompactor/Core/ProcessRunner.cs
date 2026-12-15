// Copyright (c) 2026 Intel Corporation
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace WslDiskCompactor.Core
{
    internal sealed class ProcessResult
    {
        public ProcessResult(int exitCode, IReadOnlyList<string> lines)
        {
            ExitCode = exitCode;
            Lines = lines;
        }

        public int ExitCode { get; private set; }
        public IReadOnlyList<string> Lines { get; private set; }
        public string Text { get { return string.Join(Environment.NewLine, Lines); } }
    }

    // Splits on \r as well as \n because zerofree redraws its percentage with bare carriage returns.
    internal sealed class LineSplitter
    {
        private readonly StringBuilder current = new StringBuilder();
        private bool lastWasCarriageReturn;

        public void Append(char[] buffer, int count, Action<string> emit)
        {
            for (int i = 0; i < count; i++)
            {
                char c = buffer[i];
                if (c == '\n')
                {
                    if (!lastWasCarriageReturn)
                    {
                        Flush(emit);
                    }
                    lastWasCarriageReturn = false;
                }
                else if (c == '\r')
                {
                    Flush(emit);
                    lastWasCarriageReturn = true;
                }
                else
                {
                    lastWasCarriageReturn = false;
                    current.Append(c);
                }
            }
        }

        public void Flush(Action<string> emit)
        {
            if (current.Length > 0)
            {
                string line = current.ToString();
                current.Clear();
                emit(line);
            }
        }
    }

    internal static class ProcessRunner
    {
        public static async Task<ProcessResult> RunAsync(string fileName, IEnumerable<string> args, Action<string> onLine, CancellationToken cancellationToken)
        {
            ProcessStartInfo startInfo = CreateStartInfo(fileName, args);
            startInfo.RedirectStandardOutput = true;
            startInfo.RedirectStandardError = true;
            startInfo.RedirectStandardInput = true;
            startInfo.StandardOutputEncoding = new UTF8Encoding(false);
            startInfo.StandardErrorEncoding = new UTF8Encoding(false);

            List<string> lines = new List<string>();
            Action<string> sink = delegate (string line)
            {
                lock (lines)
                {
                    lines.Add(line);
                }
                if (onLine != null)
                {
                    onLine(line);
                }
            };

            using (Process process = Process.Start(startInfo))
            {
                // wsl.exe reads stdin when it has a console; closing it gives the child an immediate EOF.
                process.StandardInput.Close();
                using (cancellationToken.Register(delegate { TryKill(process); }))
                {
                    Task output = PumpAsync(process.StandardOutput, sink);
                    Task error = PumpAsync(process.StandardError, sink);
                    await Task.WhenAll(output, error).ConfigureAwait(false);
                    await Task.Run(delegate { process.WaitForExit(); }).ConfigureAwait(false);
                }
                cancellationToken.ThrowIfCancellationRequested();
                lock (lines)
                {
                    return new ProcessResult(process.ExitCode, lines.ToArray());
                }
            }
        }

        // The caller owns the returned process and must Dispose it.
        public static Process StartDetached(string fileName, IEnumerable<string> args)
        {
            return Process.Start(CreateStartInfo(fileName, args));
        }

        public static void TryKill(Process process)
        {
            try
            {
                if (!process.HasExited)
                {
                    process.Kill();
                }
            }
            catch (InvalidOperationException)
            {
            }
            catch (System.ComponentModel.Win32Exception)
            {
            }
        }

        private static ProcessStartInfo CreateStartInfo(string fileName, IEnumerable<string> args)
        {
            ProcessStartInfo startInfo = new ProcessStartInfo(fileName, CommandLine.Join(args))
            {
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            // Makes wsl.exe print UTF-8 instead of UTF-16.
            startInfo.EnvironmentVariables["WSL_UTF8"] = "1";
            return startInfo;
        }

        private static async Task PumpAsync(StreamReader reader, Action<string> emit)
        {
            LineSplitter splitter = new LineSplitter();
            char[] buffer = new char[4096];
            int read;
            while ((read = await reader.ReadAsync(buffer, 0, buffer.Length).ConfigureAwait(false)) > 0)
            {
                splitter.Append(buffer, read, emit);
            }
            splitter.Flush(emit);
        }
    }
}
