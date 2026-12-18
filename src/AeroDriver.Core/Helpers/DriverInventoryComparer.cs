using System;
using System.Collections.Generic;
using System.Linq;
using AeroDriver.Core.Models;

namespace AeroDriver.Core.Helpers
{
    /// <summary>
    /// ドライバーパッケージ棚卸しスナップショット同士の決定的な差分計算。
    /// 公開 INF 名をキーにし、追加・削除・内容変更の3種類だけを返す純粋ロジック。
    /// </summary>
    public static class DriverInventoryComparer
    {
        public static DriverInventoryDiff Compare(
            DriverInventorySnapshot current, DriverInventorySnapshot baseline)
        {
            ArgumentNullException.ThrowIfNull(current);
            ArgumentNullException.ThrowIfNull(baseline);

            var currentByName = Index(current.Packages);
            var baselineByName = Index(baseline.Packages);
            var diff = new DriverInventoryDiff();

            foreach (var (name, currentEntry) in currentByName.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (!baselineByName.TryGetValue(name, out var baselineEntry))
                {
                    diff.Added.Add(currentEntry);
                }
                else if (!Equivalent(currentEntry, baselineEntry))
                {
                    diff.Changed.Add(new DriverInventoryChange
                    {
                        Baseline = baselineEntry,
                        Current = currentEntry,
                    });
                }
            }

            foreach (var (name, baselineEntry) in baselineByName.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase))
            {
                if (!currentByName.ContainsKey(name))
                    diff.Removed.Add(baselineEntry);
            }

            return diff;
        }

        private static IReadOnlyDictionary<string, DriverInventoryEntry> Index(
            IEnumerable<DriverInventoryEntry>? packages)
        {
            var result = new Dictionary<string, DriverInventoryEntry>(StringComparer.OrdinalIgnoreCase);
            if (packages == null) return result;
            foreach (var package in packages)
            {
                if (package == null || string.IsNullOrWhiteSpace(package.InfName)) continue;
                // スナップショット生成時点で一意化しているが、手編集された外部 JSON も
                // 読み得るため、ここでも決定的に最初の1件を優先する
                if (!result.ContainsKey(package.InfName))
                    result.Add(package.InfName, package);
            }
            return result;
        }

        private static bool Equivalent(DriverInventoryEntry a, DriverInventoryEntry b)
            => string.Equals(a.DriverProviderName, b.DriverProviderName, StringComparison.Ordinal)
               && string.Equals(a.DeviceClass, b.DeviceClass, StringComparison.Ordinal)
               && string.Equals(a.DriverVersion, b.DriverVersion, StringComparison.Ordinal)
               && a.DriverDate.Date == b.DriverDate.Date
               && a.IsWHQLCertified == b.IsWHQLCertified;
    }
}
