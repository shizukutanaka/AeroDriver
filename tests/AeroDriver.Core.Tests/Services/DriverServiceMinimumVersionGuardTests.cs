using AeroDriver.Core.Models;
using AeroDriver.Core.Services;
using FluentAssertions;
using Xunit;

namespace AeroDriver.Core.Tests.Services;

public class DriverServiceMinimumVersionGuardTests
{
    private static DriverInfo Candidate(string version, string hardwareId = @"PCI\VEN_1000&DEV_0001")
        => new() { HardwareID = hardwareId, DriverVersion = version };

    [Theory]
    [InlineData("1.0.0.0")]
    [InlineData("2.0.0.0")]
    public void MinimumVersionGuard_SameOrOlderCandidate_IsBlocked(string candidateVersion)
    {
        var installed = new[]
        {
            new DriverInfo { HardwareID = @"PCI\VEN_1000&DEV_0001", DriverVersion = "2.0.0.0" },
        };

        DriverService.IsBlockedByMinimumVersionGuard(Candidate(candidateVersion), installed)
            .Should().BeTrue();
    }

    [Fact]
    public void MinimumVersionGuard_NewerCandidate_IsAllowed()
    {
        var installed = new[]
        {
            new DriverInfo { HardwareID = @"PCI\VEN_1000&DEV_0001", DriverVersion = "2.0.0.0" },
        };

        DriverService.IsBlockedByMinimumVersionGuard(Candidate("2.0.0.1"), installed)
            .Should().BeFalse();
    }

    [Fact]
    public void MinimumVersionGuard_UsesNewestEntryWhenHardwareIdIsDuplicated()
    {
        var installed = new[]
        {
            new DriverInfo { HardwareID = @"PCI\VEN_1000&DEV_0001", DriverVersion = "1.0.0.0" },
            new DriverInfo { HardwareID = @"PCI\VEN_1000&DEV_0001", DriverVersion = "3.0.0.0" },
        };

        DriverService.IsBlockedByMinimumVersionGuard(Candidate("2.0.0.0"), installed)
            .Should().BeTrue();
    }

    [Fact]
    public void MinimumVersionGuard_NoMatchingCurrentDriver_IsNotDowngradeEvidence()
    {
        var installed = new[]
        {
            new DriverInfo { HardwareID = @"USB\VID_1234&PID_5678", DriverVersion = "9.0.0.0" },
        };

        DriverService.IsBlockedByMinimumVersionGuard(Candidate("1.0.0.0"), installed)
            .Should().BeFalse();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void MinimumVersionGuard_MissingCandidateVersion_IsNotEvaluable(string? version)
    {
        DriverService.CanEvaluateMinimumVersionGuard(Candidate(version!)).Should().BeFalse();
    }
}
