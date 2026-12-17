using Algorand;
using AVMTradeReporter.Models.Data.Enums;

namespace AVMTradeReporter.Processors.Pool
{
    /// <summary>
    /// A pool is keyed by its escrow address everywhere (cache, Redis, Elasticsearch, aggregated pairs), so a pool stored
    /// under an address that is not the pool's own is a second copy of that pool: its reserves count twice in the pair.
    /// The address handed to a pool processor is not always derived from chain data by us (the reload endpoint took it
    /// from the query string, a swap processor takes it from the receiver of the deposit), hence this check:
    /// <list type="bullet">
    /// <item>every protocol: the address is a valid Algorand address;</item>
    /// <item>Biatec and Pact: the pool is an application and its escrow is the application's own address.</item>
    /// </list>
    /// A Tiny pool is a logic signature account holding local state of the Tiny validator application, so its address
    /// cannot be derived from the application id; a pool already labelled <see cref="DEXProtocol.Scam"/> keeps the address
    /// it was stored under. Both get the format check only.
    /// </summary>
    public static class PoolAddressValidator
    {
        /// <summary>True when the pools of the protocol are applications whose escrow is the application address.</summary>
        public static bool IsApplicationEscrowProtocol(DEXProtocol protocol) => protocol == DEXProtocol.Biatec || protocol == DEXProtocol.Pact;

        public static bool IsValidAddress(string? address)
        {
            if (string.IsNullOrEmpty(address) || address.Length != 58) return false;
            try
            {
                // the constructor checks the base32 alphabet and the checksum; the round trip rejects a non canonical spelling
                return new Address(address).EncodeAsString() == address;
            }
            catch (Exception)
            {
                return false;
            }
        }

        /// <summary>Why the address cannot be the escrow of the pool, or null when it can.</summary>
        public static string? GetViolation(DEXProtocol protocol, string? address, ulong appId)
        {
            if (!IsValidAddress(address)) return "the pool address is not a valid address";
            if (IsApplicationEscrowProtocol(protocol))
            {
                if (appId == 0) return "the pool application id is missing";
                if (Address.ForApplication(appId).EncodeAsString() != address) return $"the pool address is not the address of application {appId}";
            }
            return null;
        }

        /// <summary>
        /// Why a stored pool cannot be a real pool, or null when nothing speaks against it. Unlike a load, a stored pool
        /// without an application id is not a violation: there is nothing to compare its address with, and a record is
        /// only ever removed on evidence.
        /// </summary>
        public static string? GetViolation(AVMTradeReporter.Models.Data.Pool pool)
        {
            if (!IsValidAddress(pool.PoolAddress)) return "the pool address is not a valid address";
            if (pool.PoolAppId == 0) return null;
            return GetViolation(pool.Protocol, pool.PoolAddress, pool.PoolAppId);
        }

        /// <summary>
        /// A stored key for a log line: the key of an invalid record is arbitrary caller input, so control characters are
        /// replaced (no forged log lines) and the length is capped.
        /// </summary>
        public static string ForLog(string? value)
        {
            if (value == null) return "(null)";
            var cut = value.Length > 80 ? value.Substring(0, 80) + "..." : value;
            return new string(cut.Select(c => char.IsControl(c) ? '?' : c).ToArray());
        }

        /// <exception cref="InvalidPoolAddressException">The address cannot be the escrow of the pool.</exception>
        public static void EnsureValid(DEXProtocol protocol, string? address, ulong appId)
        {
            var violation = GetViolation(protocol, address, appId);
            if (violation != null) throw new InvalidPoolAddressException(violation);
        }
    }

    /// <summary>
    /// The address given for a pool cannot be that pool's escrow. The message never repeats the address: it may be
    /// arbitrary caller input.
    /// </summary>
    public class InvalidPoolAddressException : Exception
    {
        public InvalidPoolAddressException(string message) : base(message) { }
    }
}
