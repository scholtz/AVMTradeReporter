namespace AVMTradeReporter.Processors.Pool
{
    /// <summary>
    /// Thrown by a pool processor when the pool application's OWN state lacks a key every pool of that protocol has: the
    /// chain refutes that the application is such a pool. Only this exception counts as that evidence (issue #52, the
    /// start-up verification in <c>PoolRepository</c> deletes a record on it) - an algod error, a timeout or a failed
    /// secondary read (a config application, an asset, a box) throws anything else and proves nothing.
    /// </summary>
    public class PoolStateMismatchException : Exception
    {
        public PoolStateMismatchException(string message) : base(message)
        {
        }
    }
}
