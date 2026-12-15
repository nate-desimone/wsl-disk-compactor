// Copyright (c) 2026 Intel Corporation
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;

namespace WslDiskCompactor
{
    public static class Program
    {
        private static readonly object AssemblyCacheLock = new object();
        private static readonly Dictionary<string, Assembly> AssemblyCache = new Dictionary<string, Assembly>();

        [STAThread]
        public static int Main()
        {
            // Must be registered before anything touches the WPF-UI assemblies embedded in this exe.
            AppDomain.CurrentDomain.AssemblyResolve += ResolveEmbeddedAssembly;
            return RunApplication();
        }

        // Kept out of Main() so the JIT does not load App, and with it WPF-UI, before the resolver exists.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static int RunApplication()
        {
            App app = new App();
            app.InitializeComponent();
            return app.Run();
        }

        private static Assembly ResolveEmbeddedAssembly(object sender, ResolveEventArgs args)
        {
            string simpleName = new AssemblyName(args.Name).Name;
            if (simpleName.EndsWith(".resources", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
            lock (AssemblyCacheLock)
            {
                Assembly cached;
                if (AssemblyCache.TryGetValue(simpleName, out cached))
                {
                    return cached;
                }
                using (Stream stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("EmbeddedAssemblies." + simpleName + ".dll"))
                {
                    if (stream == null)
                    {
                        return null;
                    }
                    byte[] bytes = new byte[stream.Length];
                    int offset = 0;
                    while (offset < bytes.Length)
                    {
                        int read = stream.Read(bytes, offset, bytes.Length - offset);
                        if (read == 0)
                        {
                            break;
                        }
                        offset += read;
                    }
                    Assembly loaded = Assembly.Load(bytes);
                    AssemblyCache[simpleName] = loaded;
                    return loaded;
                }
            }
        }
    }
}
