// Copyright (c) 2026 Intel Corporation
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WslDiskCompactor.Core
{
    [DataContract]
    internal sealed class RecoveryRecord
    {
        [DataMember] public string HelperName { get; set; }
        // Null until the disk is about to be attached.
        [DataMember] public string VhdPath { get; set; }
        [DataMember] public string WorkDirectory { get; set; }
        [DataMember] public DateTime StartedUtc { get; set; }
    }

    // Written before the first step that changes WSL state, so a crash can be cleaned up on the next launch.
    internal sealed class RecoveryJournal
    {
        private readonly string path;

        public RecoveryJournal(string path)
        {
            this.path = path;
        }

        public bool Exists
        {
            get { return File.Exists(path); }
        }

        public void Save(RecoveryRecord record)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path));
            string temp = path + ".tmp";
            using (FileStream stream = File.Create(temp))
            {
                new DataContractJsonSerializer(typeof(RecoveryRecord)).WriteObject(stream, record);
            }
            if (File.Exists(path))
            {
                File.Delete(path);
            }
            File.Move(temp, path);
        }

        // Null when there is no journal or it cannot be read.
        public RecoveryRecord Load()
        {
            try
            {
                using (FileStream stream = File.OpenRead(path))
                {
                    return (RecoveryRecord)new DataContractJsonSerializer(typeof(RecoveryRecord)).ReadObject(stream);
                }
            }
            catch (Exception e)
            {
                if (e is IOException || e is SerializationException || e is UnauthorizedAccessException)
                {
                    return null;
                }
                throw;
            }
        }

        public void Delete()
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    internal static class RecoveryService
    {
        public static bool IsNeeded(RecoveryJournal journal, IEnumerable<LxssRegistration> registrations)
        {
            return journal.Exists || WslDistroCatalog.IsHelperRegistered(registrations);
        }

        // Every step is best effort because the state it undoes may not exist.
        public static async Task RunAsync(IWslCli wsl, RecoveryJournal journal, Action<string> log, CancellationToken cancellationToken)
        {
            RecoveryRecord record = journal.Load();
            if (record != null && !string.IsNullOrEmpty(record.VhdPath))
            {
                await TryAsync(log, "Detaching " + record.VhdPath, () => wsl.UnmountVhdAsync(record.VhdPath, cancellationToken)).ConfigureAwait(false);
            }

            string helper = record != null && !string.IsNullOrEmpty(record.HelperName) ? record.HelperName : WslDistroCatalog.HelperName;
            if (WslDistroCatalog.IsHelperRegistered(WslDistroCatalog.ReadRegistry()))
            {
                await TryAsync(log, "Stopping " + helper, () => wsl.TerminateAsync(helper, cancellationToken)).ConfigureAwait(false);
                await TryAsync(log, "Unregistering " + helper, () => wsl.UnregisterAsync(helper, cancellationToken)).ConfigureAwait(false);
            }
            await TryAsync(log, "Shutting down WSL", () => wsl.ShutdownAsync(cancellationToken)).ConfigureAwait(false);

            if (record != null && !string.IsNullOrEmpty(record.WorkDirectory))
            {
                TryDeleteDirectory(record.WorkDirectory);
            }
            if (WslDistroCatalog.IsHelperRegistered(WslDistroCatalog.ReadRegistry()))
            {
                throw new CompactionException("The helper distro " + helper + " is still registered. Run \"wsl --unregister " + helper + "\" in an administrator terminal.");
            }
            journal.Delete();
        }

        public static void TryDeleteDirectory(string directory)
        {
            try
            {
                if (Directory.Exists(directory))
                {
                    Directory.Delete(directory, true);
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }

        private static async Task TryAsync(Action<string> log, string description, Func<Task> action)
        {
            log(description);
            try
            {
                await action().ConfigureAwait(false);
            }
            catch (WslCommandException e)
            {
                log("  " + e.Message);
            }
        }
    }
}
