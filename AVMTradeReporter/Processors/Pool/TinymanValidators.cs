namespace AVMTradeReporter.Processors.Pool
{
    /// <summary>
    /// The Tinyman validator applications of the indexed network (issue #52). A Tiny pool is a logic signature account
    /// holding local state of the validator, and the Tiny processors are selected by the first application argument
    /// alone and read the reserves from the local delta of whatever application was called. Without this list a group
    /// [pay -> X][call of an own application with the "swap" argument], X opted into it with Tiny-shaped local state,
    /// registered a "Tiny" pool with chosen assets and reserves that fed its pair's price and TVL.
    ///
    /// Only the validator can write its local state, and it lets only the pool logic signature of its own id and the two
    /// assets opt in, so an account with Tiny pool state in a listed application is a real pool. A copy of the validator
    /// program deployed by someone else is another application id and is not listed.
    ///
    /// Configured once at start (Program.cs) from AppConfiguration, before anything loads a pool; until then (tests,
    /// tools) the list of Algorand mainnet, the default network of AppConfiguration.
    /// </summary>
    public static class TinymanValidators
    {
        public const ulong MainnetV2 = 1002541853;
        public const ulong MainnetV11 = 552635992;
        public const ulong TestnetV2 = 148607000;

        private static volatile IReadOnlySet<ulong> _appIds = new HashSet<ulong>(DefaultsFor("mainnet-v1.0"));

        /// <summary>
        /// The known validators of a network: Algorand mainnet v2 and v1.1, testnet v2. Voi and any other network: none
        /// (no Tinyman deployment), so no Tiny event or pool is accepted there unless configured.
        /// </summary>
        public static IReadOnlyCollection<ulong> DefaultsFor(string? genesisId) => genesisId switch
        {
            "mainnet-v1.0" => new[] { MainnetV2, MainnetV11 },
            "testnet-v1.0" => new[] { TestnetV2 },
            _ => Array.Empty<ulong>(),
        };

        /// <summary>Uses <paramref name="configured"/> when given, otherwise <see cref="DefaultsFor"/> the network.</summary>
        public static void Configure(string? genesisId, IEnumerable<ulong>? configured)
        {
            _appIds = new HashSet<ulong>(configured ?? DefaultsFor(genesisId));
        }

        public static IReadOnlySet<ulong> AppIds => _appIds;

        public static bool IsValidator(ulong appId) => appId != 0 && _appIds.Contains(appId);
    }
}
