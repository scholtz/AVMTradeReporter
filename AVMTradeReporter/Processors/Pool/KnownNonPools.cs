namespace AVMTradeReporter.Processors.Pool
{
    /// <summary>
    /// The stored "Tiny" records that are no pools (issue #61): registered before issue #52 limited Tiny pools to the
    /// Tinyman validators, never updated since, and still counted in their pairs. A start removes exactly these.
    ///
    /// A list and not a rule on purpose. Ingest refuses new ones, so the set is closed: these five are every Tiny record of
    /// an application that is not a validator on mainnet, testnet and Voi on 2026-12-20. GET /api/pool hides pools with
    /// unknown asset decimals, so its result was compared with the raw cache count (/api/pool/stats): equal on testnet and
    /// Voi, 6 more on mainnet, all real pools of 1002541853 whose asset was destroyed. Each listed one was checked on chain by hand; a rule that judges unknown records at start has to tell a forgery from a real pool with a wrong label
    /// while algod may be slow or down, and kept finding ways to delete a real pool (PR #60).
    ///
    /// Address AND application id must match: a real pool registered later at one of the addresses is another application.
    /// Each application exists on one network only today. Ids are per network though, and an escrow address follows from the
    /// id, so another network may one day have a real Pact / Biatec pool at the first one: only records labelled Tiny are
    /// removed, and no Tiny pool of these applications is accepted on any network. An application the operator configured
    /// as a validator (AppConfiguration.TinymanValidatorAppIds) is never a non-pool: its events are accepted.
    /// </summary>
    public static class KnownNonPools
    {
        private static readonly IReadOnlySet<(string Address, ulong AppId)> _records = new HashSet<(string Address, ulong AppId)>
        {
            // mainnet: the escrow of Tinyman's lending-pool liquidity router. Its global state is the ids of the Tinyman and
            // Folks applications it calls; it holds no reserves, the pools it routes to are stored under their own address
            ("OGB5PTIDWUQD7SJ5YKRQDJNIMHXO6H6XP3OZ52G4JZJ6ZNLLEDEL2NUL74", 1385499515),
            // testnet: accounts of a copy of the Tinyman v2 validator deployed by another creator; none of them is opted
            // into a Tinyman validator of any version
            ("3C6F5YCMS2RBYNKJM6FH75UDOBZM2BJRN2GAGYVZD6OPVALH4CLF5KXEHY", 771952088),
            ("EDLYJXX4KT6YCGAWHDIB4KYGZJ2RRFOZXYPSWGQSBFC2BVXJI2JN4VXGEQ", 771952088),
            ("OUXXTZMBJHLJD5CUCZ52GZKDCYF6U52MGG4T27NNTG5TNUAA6QBCPQWIK4", 771952088),
            ("UB7Q7V6L54TUY4BQ65RRXGOCOOIK2BHYOJ2N37AAPOF6QK4MVZPSYABRPQ", 771952088),
        };

        public static IReadOnlyCollection<(string Address, ulong AppId)> Records => _records;

        public static bool Contains(string? address, ulong appId) => address != null && _records.Contains((address, appId)) && !TinymanValidators.IsValidator(appId);
    }
}
