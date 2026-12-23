namespace AVMTradeReporter.Processors.SWAP
{
    /// <summary>
    /// The input of a swap that was really spent. A fixed-output swap deposits the most the trader accepts to pay and the pool
    /// returns the change in its first inner transaction; counting the whole deposit misprices the trade by the trader's
    /// slippage setting (~11 % on the FOLKS charts, issue #64).
    /// </summary>
    internal static class SwapDeposit
    {
        /// <summary>The deposit without the returned change; a refund that is not smaller than the deposit is no change and is ignored.</summary>
        public static ulong Net(ulong deposit, ulong refund) => refund < deposit ? deposit - refund : deposit;
    }
}
