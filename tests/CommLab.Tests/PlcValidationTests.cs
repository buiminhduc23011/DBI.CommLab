using DBI.CommLab.Models;
using DBI.CommLab.Runtime;

namespace CommLab.Tests;

public sealed class PlcValidationTests
{
    [Theory]
    [InlineData("Modbus TCP", " 00001 ", "Bool", true, true)]
    [InlineData("Modbus TCP", "040001", "Int16", true, true)]
    [InlineData("Modbus TCP", "010001", "Bool", true, false)]
    [InlineData("Modbus TCP", "40001", "Bool", false, false)]
    [InlineData("Modbus TCP", "30001", "Float", true, false)]
    [InlineData("Modbus TCP", "C22", "Bool", true, true)]
    [InlineData("Modbus TCP", "HR0", "Float", true, true)]
    [InlineData("Modbus TCP", "IR12", "Int16", true, false)]
    [InlineData("Modbus TCP", "IR12", "Bool", false, false)]
    [InlineData("Modbus TCP", "DI12", "Bool", true, false)]
    [InlineData("Modbus TCP", "00000", "Bool", false, false)]
    [InlineData("Siemens S7-1200", "DB1.DBX2.7", "Bool", true, true)]
    [InlineData("Siemens S7-1200", "Db10.dbW4", "Int16", true, true)]
    [InlineData("Siemens S7-1200", "I0.0", "Bool", true, false)]
    [InlineData("Siemens S7-1200", "MW4", "Bool", false, false)]
    [InlineData("Siemens S7-1500", "DB1.DBD8", "Float", true, true)]
    [InlineData("Siemens S7-1500", "IW2", "Int16", true, false)]
    [InlineData("Siemens S7-1500", "Q1.8", "Bool", false, false)]
    [InlineData("Siemens S7-1500", "MW-1", "UInt16", false, false)]
    [InlineData("Mitsubishi FX3U", "X1F", "Bool", true, false)]
    [InlineData("Mitsubishi FX3U", "M0", "Int16", false, false)]
    [InlineData("Mitsubishi FX3U", "D12", "UInt16", true, true)]
    [InlineData("Mitsubishi FX5U", "Y0", "Bool", true, false)]
    [InlineData("Mitsubishi FX5U", "SM2", "Bool", true, true)]
    [InlineData("Mitsubishi FX5U", "ZR0", "Bool", false, false)]
    [InlineData("Delta AS", "Y10", "Bool", true, false)]
    [InlineData("Delta AS", "D0", "Int32", true, true)]
    [InlineData("Delta AS", "X10", "Int16", false, false)]
    [InlineData("Delta DVP", "X10", "Bool", true, false)]
    [InlineData("Delta DVP", "M0", "Bool", true, true)]
    [InlineData("Delta DVP", "D0", "Bool", false, false)]
    public void MatchesLegacyAddressAndAccess(string protocol, string address, string type, bool valid, bool writable)
    {
        Assert.Equal(valid, PlcRules.AddressError(protocol, address, type) == null);
        Assert.Equal(writable, PlcRules.Writable(protocol, address, type));
    }

    [Theory]
    [InlineData("Modbus TCP", "00001", "Bool", "00002", "00003")]
    [InlineData("Modbus TCP", "040001", "Int32", "040003", "040005")]
    [InlineData("Modbus TCP", "C9", "Bool", "C10", "C11")]
    [InlineData("Siemens S7-1200", "DB1.DBX2.7", "Bool", "DB1.DBX3.0", "DB1.DBX3.1")]
    [InlineData("Siemens S7-1500", "DB2.DBW0", "Int16", "DB2.DBW2", "DB2.DBW4")]
    [InlineData("Mitsubishi FX5U", "X0F", "Bool", "X10", "X11")]
    [InlineData("Delta DVP", "D2", "Int16", "D3", "D4")]
    public void SequentialUsesAddressWidthAndDataSize(string protocol, string start, string type, string second, string third)
    {
        var batch = PlcRules.Addresses(protocol, start, type, 3);
        Assert.Equal([start, second, third], batch);
        Assert.Throws<ArgumentException>(() => PlcRules.Addresses(protocol, start, type, 0));
        Assert.Throws<ArgumentException>(() => PlcRules.Addresses(protocol, start, type, 101));
    }

    [Fact]
    public void SequentialAbortsBeforeRollingToAnotherAreaOrWrappingWireOffsets()
    {
        Assert.Throws<ArgumentException>(() => PlcRules.Addresses("Modbus TCP", "09999", "Bool", 2));
        Assert.Throws<ArgumentException>(() => PlcRules.Addresses("Modbus TCP", "C65536", "Bool", 2));
        Assert.Equal(100, PlcRules.Addresses("Modbus TCP", "40001", "Int16", 100).Count);
    }

    [Theory]
    [InlineData("127.0.0.1", 1, 200, 0, true)]
    [InlineData("255.255.255.255", 65535, 6000, 255, true)]
    [InlineData("256.0.0.1", 502, 1000, 1, false)]
    [InlineData("127.1", 502, 1000, 1, false)]
    [InlineData("127.0.0.1", 65536, 1000, 1, false)]
    [InlineData("127.0.0.1", 502, 199, 1, false)]
    [InlineData("127.0.0.1", 502, 200, 256, false)]
    public void ConnectionLimitsMatchForm(string host, int port, int interval, int unit, bool valid)
    {
        var p = new PlcProfile { Host = host, Port = port, StationId = unit, PollIntervalMs = interval };
        Assert.Equal(valid, PlcRules.ProfileError(p) == null);
    }

    [Theory]
    [InlineData("Bool", "true", true)]
    [InlineData("Bool", "1", true)]
    [InlineData("Bool", "2", false)]
    [InlineData("Int16", "32768", false)]
    [InlineData("UInt16", "-1", false)]
    [InlineData("Int32", "-2147483648", true)]
    [InlineData("UInt32", "4294967295", true)]
    [InlineData("Float", "1.25", true)]
    [InlineData("Float", "1,25", false)]
    [InlineData("Float", "NaN", false)]
    [InlineData("Float", "1e100", false)]
    public void RejectsOutOfRangeOrAmbiguousWrites(string type, string input, bool valid) =>
        Assert.Equal(valid, PlcRules.ValueError(type, input) == null);
}
