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
        public const ulong MainnetV10 = 350338509;
        public const ulong TestnetV2 = 148607000;
        public const ulong TestnetV11 = 62368684;
        public const ulong TestnetV10 = 21580889;

        private static volatile IReadOnlySet<ulong> _appIds = new HashSet<ulong>(DefaultsFor("mainnet-v1.0"));
        private static volatile string _genesisId = "mainnet-v1.0";

        /// <summary>
        /// The official validators of a network, every version, mainnet / testnet (checked on chain: each version has the
        /// same program on both networks, and the v1 ones share their deployer): v2 1002541853 / 148607000, v1.1
        /// 552635992 / 62368684, v1.0 350338509 / 21580889. A v1
        /// pool keeps its reserves under other keys ("s1" / "s2"), which the Tiny processors do not read, so it is never
        /// registered - listed so that no v1 record is ever taken for a forgery. Voi and any other network: none (no Tinyman
        /// deployment), so no Tiny event or pool is accepted there unless configured.
        /// </summary>
        public static IReadOnlyCollection<ulong> DefaultsFor(string? genesisId) => genesisId switch
        {
            "mainnet-v1.0" => new[] { MainnetV2, MainnetV11, MainnetV10 },
            "testnet-v1.0" => new[] { TestnetV2, TestnetV11, TestnetV10 },
            _ => Array.Empty<ulong>(),
        };

        /// <summary>
        /// The <see cref="DefaultsFor"/> the network plus <paramref name="configured"/>: a configured list adds validators
        /// (a new Tinyman version, another network) but can never drop a default one - the start-up cleanup deletes the
        /// Tiny records of applications that are not listed, so a list missing a version must not exist.
        /// </summary>
        public static void Configure(string? genesisId, IEnumerable<ulong>? configured)
        {
            var appIds = new HashSet<ulong>(DefaultsFor(genesisId));
            if (configured != null) appIds.UnionWith(configured.Where(id => id != 0));
            _appIds = appIds;
            _genesisId = genesisId ?? string.Empty;
        }

        public static IReadOnlySet<ulong> AppIds => _appIds;

        /// <summary>
        /// The network the list was configured for. Nothing is deleted on the list unless algod serves this network
        /// (a deployment without GenesisId falls back to the mainnet list - on another network that list says nothing).
        /// </summary>
        public static string GenesisId => _genesisId;

        public static bool IsValidator(ulong appId) => appId != 0 && _appIds.Contains(appId);
    }
}
