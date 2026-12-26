using Nethereum.ABI.FunctionEncoding.Attributes;
using Nethereum.Contracts;
using System.Numerics;

namespace Orchestrator.Services.Blockchain;

/// <summary>
/// contracts/DeCloudPayouts.sol as this program sees it: only the functions and
/// events it uses. Amounts are in units of USDC, which has 6 decimals.
/// </summary>
public static class PayoutContract
{
    /// <summary>The contract's WAIT: how long new earnings wait before they can be withdrawn.</summary>
    public static readonly TimeSpan Wait = TimeSpan.FromHours(24);

    [Function("addEarnings")]
    public class AddEarnings : FunctionMessage
    {
        [Parameter("tuple[]", "lines", 1, "Line")]
        public List<Line> Lines { get; set; } = [];
    }

    [Struct("Line")]
    public class Line
    {
        [Parameter("address", "payee", 1)]
        public string Payee { get; set; } = string.Empty;

        [Parameter("uint128", "earnedBefore", 2)]
        public BigInteger EarnedBefore { get; set; }

        [Parameter("uint128", "amount", 3)]
        public BigInteger Amount { get; set; }

        [Parameter("uint128[9]", "parts", 4)]
        public List<BigInteger> Parts { get; set; } = [];
    }

    /// <summary>Emitted for each line that was added. Skipped lines emit nothing.</summary>
    [Event("EarningsAdded")]
    public class EarningsAdded : IEventDTO
    {
        [Parameter("address", "payee", 1, true)]
        public string Payee { get; set; } = string.Empty;

        [Parameter("uint64", "round", 2, true)]
        public BigInteger Round { get; set; }

        [Parameter("uint256", "amount", 3)]
        public BigInteger Amount { get; set; }

        [Parameter("uint128[9]", "parts", 4)]
        public List<BigInteger> Parts { get; set; } = [];

        [Parameter("uint256", "freeAt", 5)]
        public BigInteger FreeAt { get; set; }
    }

    [Function("earningsOf", typeof(Earnings))]
    public class EarningsOf : FunctionMessage
    {
        [Parameter("address", "payee", 1)]
        public string Payee { get; set; } = string.Empty;
    }

    [FunctionOutput]
    public class Earnings : IFunctionOutputDTO
    {
        [Parameter("uint256", "earned", 1)]
        public BigInteger Earned { get; set; }

        [Parameter("uint256", "withdrawn", 2)]
        public BigInteger Withdrawn { get; set; }

        [Parameter("uint256", "available", 3)]
        public BigInteger Available { get; set; }

        [Parameter("uint256", "waiting", 4)]
        public BigInteger Waiting { get; set; }

        [Parameter("uint256", "freeAt", 5)]
        public BigInteger FreeAt { get; set; }
    }

    [Function("stoppedAt", "uint256")]
    public class StoppedAt : FunctionMessage
    {
        [Parameter("uint64", "round", 1)]
        public BigInteger Round { get; set; }
    }

    [Function("serverKey", "address")] public class ServerKey : FunctionMessage { }
    [Function("owner", "address")] public class Owner : FunctionMessage { }
    [Function("round", "uint64")] public class Round : FunctionMessage { }
    [Function("totalAdded", "uint256")] public class TotalAdded : FunctionMessage { }
    [Function("totalWithdrawn", "uint256")] public class TotalWithdrawn : FunctionMessage { }
}
