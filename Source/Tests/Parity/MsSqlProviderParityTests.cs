namespace PortwayApi.Tests.Parity;

using Xunit;

[Collection(nameof(MsSqlParityFixture))]
public sealed class MsSqlProviderParityTests(MsSqlParityFixture fixture)
    : ProviderParityTests<MsSqlParityFixture>(fixture);

[Collection(nameof(MsSqlParityFixture))]
public sealed class MsSqlProviderHttpParityTests(MsSqlParityFixture fixture)
    : ProviderHttpParityTests<MsSqlParityFixture>(fixture);
