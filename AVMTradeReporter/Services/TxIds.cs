using Algorand.Algod.Model.Transactions;
using Algorand.Utils;
using Newtonsoft.Json;
using Newtonsoft.Msgpack;
using System.Text;

namespace AVMTradeReporter.Services
{
    /// <summary>
    /// <see cref="Transaction.TxID"/>, byte for byte, without its cost. The SDK encodes the transaction through Newtonsoft
    /// with a NEW <see cref="OrderedContractResolver"/> on every call, so the per-type contract cache is never reused: every
    /// id re-reflects every transaction type, ~2-3 ms even for a payment. A block of 293 calls with 128 inner
    /// [pay][call with a DEX selector] pairs each (issue #56) then took ~97 s, enough to stall the indexer the way #54 did.
    /// One shared resolver (DefaultContractResolver caches thread-safely) makes it microseconds.
    /// <c>TxIdsTests</c> pin the equality with the SDK for every transaction type.
    /// </summary>
    public static class TxIds
    {
        private static readonly OrderedContractResolver Resolver = new();
        private static readonly byte[] TxSignPrefix = Encoding.UTF8.GetBytes("TX");

        /// <summary>The transaction id, exactly as <c>transaction.TxID()</c> returns it.</summary>
        public static string Of(Transaction transaction)
        {
            ArgumentNullException.ThrowIfNull(transaction);
            byte[] encoded;
            try
            {
                // what Encoder.EncodeToMsgPackOrdered does (the converters read this flag), with the shared resolver; the
                // serializer itself is cheap and created per call, so concurrent block tasks share nothing mutable but the
                // resolver's own thread-safe cache
                Algorand.Utils.Encoder.EncodeToMsgPack = true;
                using var stream = new MemoryStream();
                var serializer = new JsonSerializer
                {
                    DefaultValueHandling = DefaultValueHandling.Ignore,
                    ContractResolver = Resolver,
                    Formatting = Formatting.None,
                };
                var writer = new MessagePackWriter(stream);
                serializer.Serialize(writer, transaction);
                encoded = stream.ToArray();
            }
            finally
            {
                Algorand.Utils.Encoder.EncodeToMsgPack = false;
            }
            var toSign = new byte[TxSignPrefix.Length + encoded.Length];
            TxSignPrefix.CopyTo(toSign, 0);
            encoded.CopyTo(toSign, TxSignPrefix.Length);
            return Base32NoPadding(Digester.Digest(toSign));
        }

        private const string Base32Alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";

        /// <summary>RFC 4648 base32 without padding - the SDK's own encoder is internal.</summary>
        internal static string Base32NoPadding(byte[] data)
        {
            var result = new StringBuilder((data.Length * 8 + 4) / 5);
            int buffer = 0, bits = 0;
            foreach (var b in data)
            {
                buffer = (buffer << 8) | b;
                bits += 8;
                while (bits >= 5)
                {
                    result.Append(Base32Alphabet[(buffer >> (bits - 5)) & 31]);
                    bits -= 5;
                }
            }
            if (bits > 0) result.Append(Base32Alphabet[(buffer << (5 - bits)) & 31]);
            return result.ToString();
        }
    }
}
