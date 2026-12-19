using AeroDriver.Core.Helpers;
using AeroDriver.Core.Models;
using AeroDriver.Core.Services;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AeroDriver.Core.Tests.Services;

public class DriverInventoryTests
{
    private static DriverInventoryEntry Entry(
        string inf, string version = "1.0.0.0", string provider = "Contoso")
        => new()
        {
            InfName = inf,
            DriverVersion = version,
            DriverProviderName = provider,
            DeviceClass = "Network adapters",
            DriverDate = new DateTime(2026, 1, 2),
            IsWHQLCertified = true,
        };

    [Fact]
    public void Compare_NoChanges_ReturnsEmptyDiff()
    {
        var baseline = new DriverInventorySnapshot { Packages = { Entry("oem0.inf") } };
        var current = new DriverInventorySnapshot { Packages = { Entry("oem0.inf") } };

        var diff = DriverInventoryComparer.Compare(current, baseline);

        diff.HasChanges.Should().BeFalse();
        diff.Added.Should().BeEmpty();
        diff.Removed.Should().BeEmpty();
        diff.Changed.Should().BeEmpty();
    }

    [Fact]
    public void Compare_AddedRemovedAndChanged_AreClassifiedByPublishedInfName()
    {
        var baseline = new DriverInventorySnapshot
        {
            Packages =
            {
                Entry("oem0.inf", "1.0.0.0"),
                Entry("oem1.inf", "2.0.0.0"),
                Entry("oem2.inf", "3.0.0.0"),
            },
        };
        var current = new DriverInventorySnapshot
        {
            Packages =
            {
                Entry("oem0.inf", "1.0.0.0"),
                Entry("oem1.inf", "2.1.0.0"),
                Entry("oem3.inf", "4.0.0.0"),
            },
        };

        var diff = DriverInventoryComparer.Compare(current, baseline);

        diff.Added.Should().HaveCount(1);
        diff.Added[0].InfName.Should().Be("oem3.inf");
        diff.Removed.Should().HaveCount(1);
        diff.Removed[0].InfName.Should().Be("oem2.inf");
        diff.Changed.Should().HaveCount(1);
        diff.Changed[0].Baseline.DriverVersion.Should().Be("2.0.0.0");
        diff.Changed[0].Current.DriverVersion.Should().Be("2.1.0.0");
    }

    [Fact]
    public void Compare_InfNameCaseDifference_IsSamePackage()
    {
        var baseline = new DriverInventorySnapshot { Packages = { Entry("OEM0.INF") } };
        var current = new DriverInventorySnapshot { Packages = { Entry("oem0.inf") } };

        DriverInventoryComparer.Compare(current, baseline).HasChanges.Should().BeFalse();
    }

    [Fact]
    public void FromDrivers_DeduplicatesAndSortsByInfName()
    {
        var snapshot = DriverInventorySnapshot.FromDrivers(
            new[]
            {
                new DriverInfo { InfName = "oem9.inf", DriverVersion = "2" },
                new DriverInfo { InfName = "oem1.inf", DriverVersion = "1" },
                new DriverInfo { InfName = "OEM1.INF", DriverVersion = "duplicate" },
                new DriverInfo { InfName = null, DriverVersion = "ignored" },
            },
            new DateTime(2026, 12, 15, 0, 0, 0, DateTimeKind.Utc));

        snapshot.Packages.Should().HaveCount(2);
        snapshot.Packages[0].InfName.Should().Be("oem1.inf");
        snapshot.Packages[1].InfName.Should().Be("oem9.inf");
        snapshot.Packages[0].DriverVersion.Should().Be("1");
    }

    [Fact]
    public async Task SaveAndLoadSnapshot_RoundTripsPackages()
    {
        var service = new DriverInventoryService(
            new PnpUtilDriverSource(NullLogger<PnpUtilDriverSource>.Instance));
        var path = Path.Combine(Path.GetTempPath(), $"aerodriver_inv_{Guid.NewGuid():N}", "baseline.json");
        var snapshot = new DriverInventorySnapshot
        {
            SchemaVersion = 1,
            CapturedAtUtc = new DateTime(2026, 12, 15, 1, 2, 3, DateTimeKind.Utc),
            Packages = { Entry("oem0.inf", "1.2.3.4") },
        };

        await service.SaveSnapshotAsync(snapshot, path);
        var loaded = await service.LoadSnapshotAsync(path);

        loaded.Should().NotBeNull();
        loaded!.Packages.Should().HaveCount(1);
        loaded.Packages[0].InfName.Should().Be("oem0.inf");
        loaded.Packages[0].DriverVersion.Should().Be("1.2.3.4");
        loaded.CapturedAtUtc.Should().Be(snapshot.CapturedAtUtc);
    }

    [Fact]
    public async Task LoadSnapshot_MissingFile_ReturnsNull()
    {
        var service = new DriverInventoryService(
            new PnpUtilDriverSource(NullLogger<PnpUtilDriverSource>.Instance));
        var path = Path.Combine(Path.GetTempPath(), $"aerodriver_inv_{Guid.NewGuid():N}", "missing.json");

        var loaded = await service.LoadSnapshotAsync(path);

        loaded.Should().BeNull();
    }

    [Fact]
    public async Task LoadSnapshot_LargerThanLimit_ThrowsInvalidDataException()
    {
        var service = new DriverInventoryService(
            new PnpUtilDriverSource(NullLogger<PnpUtilDriverSource>.Instance));
        var path = Path.Combine(Path.GetTempPath(), $"aerodriver_inv_{Guid.NewGuid():N}", "baseline.json");
        var snapshot = new DriverInventorySnapshot
        {
            SchemaVersion = 1,
            CapturedAtUtc = new DateTime(2026, 12, 15, 1, 2, 3, DateTimeKind.Utc),
            Packages = { Entry("oem0.inf", "1.2.3.4") },
        };

        await service.SaveSnapshotAsync(snapshot, path);
        using (var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None))
        {
            var padding = new byte[81920];
            Array.Fill(padding, (byte)' ');
            var remaining = DriverInventoryService.MaxBaselineFileBytes + 1 - stream.Length;
            while (remaining > 0)
            {
                var chunk = (int)Math.Min(padding.Length, remaining);
                stream.Write(padding, 0, chunk);
                remaining -= chunk;
            }
        }

        Func<Task> act = () => service.LoadSnapshotAsync(path);

        await act.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task LoadSnapshot_NullPackages_ThrowsInvalidDataException()
    {
        var service = new DriverInventoryService(
            new PnpUtilDriverSource(NullLogger<PnpUtilDriverSource>.Instance));
        var path = Path.Combine(Path.GetTempPath(), $"aerodriver_inv_{Guid.NewGuid():N}", "baseline.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, """
            {"SchemaVersion":1,"CapturedAtUtc":"2026-12-15T01:02:03Z","Packages":null}
            """);

        InvalidDataException? exception = null;
        try
        {
            await service.LoadSnapshotAsync(path);
        }
        catch (InvalidDataException ex)
        {
            exception = ex;
        }

        exception.Should().NotBeNull();
        exception!.Message.Should().Contain("Packages");
    }

    [Fact]
    public async Task LoadSnapshot_MissingPackages_ThrowsInvalidDataException()
    {
        var service = new DriverInventoryService(
            new PnpUtilDriverSource(NullLogger<PnpUtilDriverSource>.Instance));
        var path = Path.Combine(Path.GetTempPath(), $"aerodriver_inv_{Guid.NewGuid():N}", "baseline.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, """
            {"SchemaVersion":1,"CapturedAtUtc":"2026-12-15T01:02:03Z"}
            """);

        InvalidDataException? exception = null;
        try
        {
            await service.LoadSnapshotAsync(path);
        }
        catch (InvalidDataException ex)
        {
            exception = ex;
        }

        exception.Should().NotBeNull();
        exception!.Message.Should().Contain("Packages");
    }

    [Fact]
    public async Task LoadSnapshot_EmptyPackages_IsValidSnapshot()
    {
        var service = new DriverInventoryService(
            new PnpUtilDriverSource(NullLogger<PnpUtilDriverSource>.Instance));
        var path = Path.Combine(Path.GetTempPath(), $"aerodriver_inv_{Guid.NewGuid():N}", "baseline.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, """
            {"SchemaVersion":1,"CapturedAtUtc":"2026-12-15T01:02:03Z","Packages":[]}
            """);

        var loaded = await service.LoadSnapshotAsync(path);

        loaded.Should().NotBeNull();
        loaded!.Packages.Should().BeEmpty();
    }

    [Fact]
    public async Task LoadSnapshot_PackagesWrongShape_ThrowsInvalidDataException()
    {
        var service = new DriverInventoryService(
            new PnpUtilDriverSource(NullLogger<PnpUtilDriverSource>.Instance));
        var wrongShapes = new[] { "{}", "123", "\"oem0.inf\"" };

        foreach (var wrongShape in wrongShapes)
        {
            var path = Path.Combine(Path.GetTempPath(), $"aerodriver_inv_{Guid.NewGuid():N}", "baseline.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, $$"""
                {"SchemaVersion":1,"CapturedAtUtc":"2026-12-15T01:02:03Z","Packages":{{wrongShape}}}
                """);

            InvalidDataException? exception = null;
            try
            {
                await service.LoadSnapshotAsync(path);
            }
            catch (InvalidDataException ex)
            {
                exception = ex;
            }

            exception.Should().NotBeNull();
            exception!.Message.Should().Contain("Packages");
            exception.Message.Should().Contain("配列");
        }
    }

    [Fact]
    public async Task LoadSnapshot_NonObjectPackageEntry_ThrowsInvalidDataExceptionWithIndex()
    {
        var service = new DriverInventoryService(
            new PnpUtilDriverSource(NullLogger<PnpUtilDriverSource>.Instance));
        var path = Path.Combine(Path.GetTempPath(), $"aerodriver_inv_{Guid.NewGuid():N}", "baseline.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, """
            {"SchemaVersion":1,"CapturedAtUtc":"2026-12-15T01:02:03Z","Packages":[123]}
            """);

        InvalidDataException? exception = null;
        try
        {
            await service.LoadSnapshotAsync(path);
        }
        catch (InvalidDataException ex)
        {
            exception = ex;
        }

        exception.Should().NotBeNull();
        exception!.Message.Should().Contain("Packages[0]");
        exception.Message.Should().Contain("オブジェクト");
    }

    [Fact]
    public async Task LoadSnapshot_PackageEntryWithoutUsableInfName_ThrowsInvalidDataExceptionWithIndex()
    {
        var service = new DriverInventoryService(
            new PnpUtilDriverSource(NullLogger<PnpUtilDriverSource>.Instance));
        var malformedEntries = new[]
        {
            "{}",
            """{"InfName":null}""",
            """{"InfName":"   "}""",
            """{"InfName":123}""",
        };

        foreach (var malformedEntry in malformedEntries)
        {
            var path = Path.Combine(Path.GetTempPath(), $"aerodriver_inv_{Guid.NewGuid():N}", "baseline.json");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await File.WriteAllTextAsync(path, $$"""
                {"SchemaVersion":1,"CapturedAtUtc":"2026-12-15T01:02:03Z","Packages":[{{malformedEntry}},{"InfName":"oem0.inf"}]}
                """);

            InvalidDataException? exception = null;
            try
            {
                await service.LoadSnapshotAsync(path);
            }
            catch (InvalidDataException ex)
            {
                exception = ex;
            }

            exception.Should().NotBeNull();
            exception!.Message.Should().Contain("Packages[0]");
            exception.Message.Should().Contain("InfName");
        }
    }

    [Fact]
    public async Task LoadSnapshot_NullPackageEntries_AreRemovedBeforeCompare()
    {
        var service = new DriverInventoryService(
            new PnpUtilDriverSource(NullLogger<PnpUtilDriverSource>.Instance));
        var path = Path.Combine(Path.GetTempPath(), $"aerodriver_inv_{Guid.NewGuid():N}", "baseline.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, """
            {"SchemaVersion":1,"CapturedAtUtc":"2026-12-15T01:02:03Z","Packages":[null,{"InfName":"oem0.inf","DriverProviderName":"Contoso","DeviceClass":"Network adapters","DriverVersion":"1.2.3.4","DriverDate":"2026-01-02T00:00:00Z","IsWHQLCertified":true}]}
            """);

        var loaded = await service.LoadSnapshotAsync(path);

        loaded.Should().NotBeNull();
        loaded!.Packages.Should().HaveCount(1);
        loaded.Packages[0].InfName.Should().Be("oem0.inf");
        Action compare = () => DriverInventoryComparer.Compare(loaded, loaded);
        compare.Should().NotThrow();
        DriverInventoryComparer.Compare(loaded, loaded).HasChanges.Should().BeFalse();
    }

    [Fact]
    public void Compare_NullPackagesAndNullEntries_AreEmptyOrSkipped()
    {
        var nullPackages = new DriverInventorySnapshot { Packages = null! };
        var mixed = new DriverInventorySnapshot
        {
            Packages = { null!, Entry("oem0.inf") },
        };

        Action act = () => DriverInventoryComparer.Compare(mixed, nullPackages);
        act.Should().NotThrow();
        var diff = DriverInventoryComparer.Compare(mixed, nullPackages);
        diff.Added.Should().HaveCount(1);
        diff.Added[0].InfName.Should().Be("oem0.inf");
        diff.Removed.Should().BeEmpty();
        diff.Changed.Should().BeEmpty();

        Action reverseAct = () => DriverInventoryComparer.Compare(nullPackages, nullPackages);
        reverseAct.Should().NotThrow();
        DriverInventoryComparer.Compare(nullPackages, nullPackages).HasChanges.Should().BeFalse();
    }

    [Fact]
    public async Task SaveSnapshot_DoesNotLeaveTemporaryFile()
    {
        var service = new DriverInventoryService(
            new PnpUtilDriverSource(NullLogger<PnpUtilDriverSource>.Instance));
        var dir = Path.Combine(Path.GetTempPath(), $"aerodriver_inv_{Guid.NewGuid():N}");
        var path = Path.Combine(dir, "baseline.json");

        await service.SaveSnapshotAsync(new DriverInventorySnapshot(), path);

        File.Exists(path).Should().BeTrue();
        Directory.GetFiles(dir, "*.tmp").Should().BeEmpty();
    }
}
