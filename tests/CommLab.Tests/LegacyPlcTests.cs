using Backend.Drivers;
using Backend.Drivers.Parsing;

namespace CommLab.Tests;

public class LegacyPlcTests
{
    private static readonly PlcConnectionConfig Connection = new("fixture", "PLC", "Modbus TCP", "fluentmodbus", new PlcEndpoint("127.0.0.1", 502, null, null, 1));

    [Theory]
    [InlineData("00001", "Bool", "coil", 0)]
    [InlineData("40001", "Int16", "holding-register", 0)]
    [InlineData("40002", "Int16", "holding-register", 1)]
    public void ParsesActualLegacyAddresses(string address, string type, string area, int offset)
    {
        var result = new PlcAddressParser().Parse(Connection, new ReadItemRequest("tag", address, type));
        Assert.Equal(address, result.CanonicalAddress);
        Assert.Equal(area, result.MemoryArea);
        Assert.Equal(offset, result.StartUnit);
    }

    [Theory]
    [InlineData("00000", "Bool")]
    [InlineData("00001", "Int16")]
    [InlineData("not-an-address", "Int16")]
    public void RejectsInvalidAddresses(string address, string type)
    {
        Assert.Throws<PlcDriverException>(() => new PlcAddressParser().Parse(Connection, new ReadItemRequest("tag", address, type)));
    }
}
