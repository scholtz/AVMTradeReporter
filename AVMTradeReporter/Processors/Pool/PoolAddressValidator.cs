using Algorand;
using AVMTradeReporter.Models.Data.Enums;

namespace AVMTradeReporter.Processors.Pool
{
    /// <summary>
    /// A pool is keyed by its escrow address everywhere (cache, Redis, Elasticsearch, aggregated pairs), so a pool stored
    /// under an address that is not the pool's own is a second copy of that pool: its reserves count twice in the pair.
    /// The address handed to a pool processor is not always derived from chain data by us (the reload endpoint took it
    /// from the query string, a swap processor takes it from the receiver of the deposit), hence this check before a pool
    /// is loaded (<see cref="EnsureValid"/>) and before an event is applied to a known pool (<see cref="GetEventViolation"/>):
    /// <list type="bullet">
    /// <item>every protocol: the address is a valid Algorand address;</item>
    /// <item>Biatec and Pact: the pool is an application and its escrow is the application's own address;</item>
    /// <item>Tiny: the application is a Tinyman validator of this network (<see cref="TinymanValidators"/>, issue #52).</item>
    /// </list>
    /// A Tiny pool is a logic signature account holding local state of the Tiny validator application, so its address
    /// cannot be derived from the application id: the validator only lets real pools hold that state, so the application
    /// check is what proves it. A pool already labelled <see cref="DEXProtocol.Scam"/> keeps the address it was stored
    /// under and gets the format check only.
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
            else if (protocol == DEXProtocol.Tiny && !TinymanValidators.IsValidator(appId))
            {
                return $"application {appId} is not a Tinyman validator";
            }
            return null;
        }

        /// <summary>
        /// Why a stored pool does not look like the pool its label says, or null. Not by itself a reason to delete it: the
        /// protocol label of a stored pool is not evidence (an event or a fallback refresh may have relabelled a real Tiny
        /// pool "Pact"), so a start removes such a record only on algod's evidence - except a Tiny record of an application
        /// that is not a Tinyman validator, which Tiny state cannot make a pool (issue #52): it is removed, unless it sits at
        /// its application's escrow and the Biatec / Pact processor loads it (PoolRepository.PurgeInvalidPoolsAsync).
        /// </summary>
        public static string? GetViolation(AVMTradeReporter.Models.Data.Pool pool)
        {
            if (!IsValidAddress(pool.PoolAddress)) return "the pool address is not a valid address";
            if (pool.PoolAppId == 0) return null;
            return GetViolation(pool.Protocol, pool.PoolAddress, pool.PoolAppId);
        }

        /// <summary>
        /// Why a trade / liquidity event must not be applied to the pool cached under its address, or null. A swap
        /// processor is selected by the first application argument and several take the pool address from the receiver of
        /// the deposit, so anyone can produce an "event" of their own application that names a real pool's address: applied,
        /// it would replace that pool's reserves and protocol with the state of the foreign application.
        /// </summary>
        public static string? GetEventViolation(AVMTradeReporter.Models.Data.Pool pool, DEXProtocol eventProtocol, string? eventPoolAddress, ulong eventPoolAppId)
        {
            if (pool.PoolAppId != 0 && eventPoolAppId != pool.PoolAppId)
            {
                return $"the event is of application {eventPoolAppId}, the pool is application {pool.PoolAppId}";
            }
            return IsApplicationEscrowProtocol(eventProtocol) || eventProtocol == DEXProtocol.Tiny ? GetViolation(eventProtocol, eventPoolAddress, eventPoolAppId) : null;
        }

        /// <summary>
        /// True when an event names the address of a known pool but is of another application: such an event is not a
        /// trade / liquidity change of that pool and is not indexed, broadcast or charted as one
        /// ([pay -> a real pool][call of an own application with a swap selector]).
        ///
        /// Only when the stored record is itself consistent. A record that cannot be the pool its label says (an
        /// application protocol at an address that is not the application's) proves nothing about the events at its
        /// address - they are still indexed; only the record is not updated from them (<see cref="GetEventViolation"/>).
        /// </summary>
        public static bool IsForeignEventForKnownPool(AVMTradeReporter.Models.Data.Pool? knownPool, DEXProtocol eventProtocol, string? eventPoolAddress, ulong eventPoolAppId)
        {
            if (knownPool == null || GetViolation(knownPool) != null) return false;
            return GetEventViolation(knownPool, eventProtocol, eventPoolAddress, eventPoolAppId) != null;
        }

        /// <summary>
        /// A stored key for a log line: the key of an invalid record is arbitrary caller input, so everything but printable
        /// ASCII is replaced - control characters and also U+2028 / U+2029, which some viewers break lines on (no forged
        /// log lines) - and the length is capped. A pool address is printable ASCII, so a real one is logged unchanged.
        /// </summary>
        public static string ForLog(string? value)
        {
            if (value == null) return "(null)";
            var cut = value.Length > 80 ? value.Substring(0, 80) + "..." : value;
            return new string(cut.Select(c => c >= ' ' && c <= '~' ? c : '?').ToArray());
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
