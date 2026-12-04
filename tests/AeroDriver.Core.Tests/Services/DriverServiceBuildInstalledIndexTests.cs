using AeroDriver.Core.Models;
using AeroDriver.Core.Services;
using FluentAssertions;
using Xunit;

namespace AeroDriver.Core.Tests.Services;

public class DriverServiceBuildInstalledIndexTests
{
    [Fact]
    public void BuildInstalledIndex_DuplicateHardwareId_DoesNotThrowAndKeepsSingleEntry()
    {
        var drivers = new[]
        {
            new DriverInfo { HardwareID = @"PCI\VEN_1000&DEV_0001", DriverVersion = "1.0.0.0" },
            new DriverInfo { HardwareID = @"PCI\VEN_1000&DEV_0001", DriverVersion = "1.0.0.0" },
        };

        var index = DriverService.BuildInstalledIndex(drivers);

        index.Count.Should().Be(1);
    }

    [Fact]
    public void BuildInstalledIndex_CaseInsensitiveDuplicateHardwareId_KeepsSingleEntry()
    {
        var drivers = new[]
        {
            new DriverInfo { HardwareID = @"PCI\VEN_1000&DEV_0001", DriverVersion = "1.0.0.0" },
            new DriverInfo { HardwareID = @"pci\ven_1000&dev_0001", DriverVersion = "2.0.0.0" },
        };

        var index = DriverService.BuildInstalledIndex(drivers);

        index.Count.Should().Be(1);
        index.ContainsKey(@"PCI\VEN_1000&DEV_0001").Should().BeTrue();
        index.ContainsKey(@"pci\ven_1000&dev_0001").Should().BeTrue();
    }

    [Fact]
    public void BuildInstalledIndex_DuplicateHardwareId_KeepsNewestVersion()
    {
        var newest = new DriverInfo { HardwareID = @"PCI\VEN_1000&DEV_0001", DriverVersion = "10.0.0.0" };
        var drivers = new[]
        {
            new DriverInfo { HardwareID = @"PCI\VEN_1000&DEV_0001", DriverVersion = "9.0.0.0" },
            newest,
        };

        var index = DriverService.BuildInstalledIndex(drivers);

        index[@"PCI\VEN_1000&DEV_0001"].Should().BeSameAs(newest);
    }

    [Fact]
    public void BuildInstalledIndex_DuplicateHardwareIdWithSameVersion_KeepsFirstEntry()
    {
        var first = new DriverInfo { HardwareID = @"PCI\VEN_1000&DEV_0001", DriverVersion = "1.0.0.0" };
        var drivers = new[]
        {
            first,
            new DriverInfo { HardwareID = @"PCI\VEN_1000&DEV_0001", DriverVersion = "1.0.0.0" },
        };

        var index = DriverService.BuildInstalledIndex(drivers);

        index[@"PCI\VEN_1000&DEV_0001"].Should().BeSameAs(first);
    }

    [Fact]
    public void BuildInstalledIndex_NullOrEmptyHardwareId_ExcludesEntry()
    {
        var drivers = new[]
        {
            new DriverInfo { HardwareID = null, DriverVersion = "1.0.0.0" },
            new DriverInfo { HardwareID = "", DriverVersion = "1.0.0.0" },
        };

        var index = DriverService.BuildInstalledIndex(drivers);

        index.Should().BeEmpty();
    }

    [Fact]
    public void BuildInstalledIndex_UniqueHardwareIds_KeepsAllEntries()
    {
        var drivers = new[]
        {
            new DriverInfo { HardwareID = @"PCI\VEN_1000&DEV_0001", DriverVersion = "1.0.0.0" },
            new DriverInfo { HardwareID = @"PCI\VEN_2000&DEV_0002", DriverVersion = "2.0.0.0" },
            new DriverInfo { HardwareID = @"USB\VID_3000&PID_0003", DriverVersion = "3.0.0.0" },
        };

        var index = DriverService.BuildInstalledIndex(drivers);

        index.Count.Should().Be(3);
        foreach (var driver in drivers)
            index.ContainsKey(driver.HardwareID!).Should().BeTrue();
    }
}
