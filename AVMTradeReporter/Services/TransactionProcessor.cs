using Algorand;
using Algorand.Algod.Model;
using Algorand.Algod.Model.Transactions;
using AVMTradeReporter.Model;
using AVMTradeReporter.Models.Data.Enums;
using AVMTradeReporter.Processors;
using AVMTradeReporter.Processors.Liqudity;
using AVMTradeReporter.Processors.SWAP;
using System;
using System.Text;
using System.Threading;

namespace AVMTradeReporter.Services
{
    public class TransactionProcessor
    {
        private readonly ILogger<TransactionProcessor> _logger;
        public Dictionary<string, ISwapProcessor> swapProcessors = new Dictionary<string, ISwapProcessor>();
        public Dictionary<string, ILiquidityProcessor> liquidityProcessors = new Dictionary<string, ILiquidityProcessor>();

        public TransactionProcessor(ILogger<TransactionProcessor> logger)
        {
            _logger = logger;
            // Initialize swap processors
            var pactSwap = new PactSwapProcessor(_logger);
            swapProcessors.Add(pactSwap.AppArg.ToLower(), pactSwap);
            var pactWeightedSwap = new PactWeightedSwapProcessor(_logger);
            swapProcessors.Add(pactWeightedSwap.AppArg.ToLower(), pactWeightedSwap);
            var pactClammSwap = new PactClammSwapProcessor(_logger);
            swapProcessors.Add(pactClammSwap.AppArg.ToLower(), pactClammSwap);
            var biatecSwap = new BiatecSwapProcessor(_logger);
            swapProcessors.Add(biatecSwap.AppArg.ToLower(), biatecSwap);
            var tinySwap = new TinySwapProcessor(_logger);
            swapProcessors.Add(tinySwap.AppArg.ToLower(), tinySwap);

            // Initialize liquidity processors
            var pactLAdd = new PactLiquidityAddProcessor(_logger);
            liquidityProcessors.Add(pactLAdd.AppArg.ToLower(), pactLAdd);
            var pactWeightedLAdd = new PactWeightedLiquidityAddProcessor(_logger);
            liquidityProcessors.Add(pactWeightedLAdd.AppArg.ToLower(), pactWeightedLAdd);
            var pactClammLAdd = new PactClammLiquidityAddProcessor(_logger);
            liquidityProcessors.Add(pactClammLAdd.AppArg.ToLower(), pactClammLAdd);
            var pactClammLAddV2 = new PactClammLiquidityAddProcessor(_logger) { AppArg = PactClammHelper.MintV2Selector };
            liquidityProcessors.Add(pactClammLAddV2.AppArg.ToLower(), pactClammLAddV2);

            var tinyLAdd = new TinyLiquidityAddProcessor(_logger);
            liquidityProcessors.Add(tinyLAdd.AppArg.ToLower(), tinyLAdd);

            var biatecLAdd = new BiatecLiquidityAddProcessor(_logger);
            liquidityProcessors.Add(biatecLAdd.AppArg.ToLower(), biatecLAdd);

            var pactLRem = new PactLiquidityRemoveProcessor(_logger);
            liquidityProcessors.Add(pactLRem.AppArg.ToLower(), pactLRem);
            var pactWeightedLRem = new PactWeightedLiquidityRemoveProcessor(_logger);
            liquidityProcessors.Add(pactWeightedLRem.AppArg.ToLower(), pactWeightedLRem);
            var pactClammLRem = new PactClammLiquidityRemoveProcessor(_logger);
            liquidityProcessors.Add(pactClammLRem.AppArg.ToLower(), pactClammLRem);
            var pactClammLRemV2 = new PactClammLiquidityRemoveProcessor(_logger) { AppArg = PactClammHelper.BurnV2Selector };
            liquidityProcessors.Add(pactClammLRemV2.AppArg.ToLower(), pactClammLRemV2);

            var tinyLRem = new TinyLiquidityRemoveProcessor(_logger);
            liquidityProcessors.Add(tinyLRem.AppArg.ToLower(), tinyLRem);

            var biatecLRem = new BiatecLiquidityRemoveProcessor(_logger);
            liquidityProcessors.Add(biatecLRem.AppArg.ToLower(), biatecLRem);
        }

        /// <summary>
        /// Registers every swap / liquidity event of the block (or only of the top-level transactions at the given 1-based
        /// positions). Returns the positions of the transactions whose processing threw (each is logged); the caller may
        /// process just those again - registrations are keyed by tx id, so that is idempotent.
        /// </summary>
        public async Task<IReadOnlyList<ulong>> ProcessBlock(CertifiedBlock block, ITradeService tradeService, ILiquidityService liquidityService, CancellationToken cancellationToken, IReadOnlySet<ulong>? onlyPositions = null)
        {
            var failed = new List<ulong>();
            try
            {
                Algorand.Algod.Model.Transactions.SignedTransaction? prevTx1 = null;
                Algorand.Algod.Model.Transactions.SignedTransaction? prevTx2 = null;
                if (block.Block?.Transactions != null)
                {
                    ulong index = 0;
                    foreach (var currTx in block.Block.Transactions)
                    {
                        index++;
                        if (onlyPositions != null && !onlyPositions.Contains(index))
                        {
                            // skipped, but it still is the previous transaction of the next one
                            prevTx2 = prevTx1;
                            prevTx1 = currTx;
                            continue;
                        }
                        try
                        {
                            currTx.Tx.FillInParamsFromBlockHeader(block.Block);
                            var txId = currTx.Tx.TxID();
                            await this.ProcessTransaction(currTx, prevTx1, prevTx2, block.Block, currTx.Tx.Group, txId, currTx.Tx.Sender, TxState.Confirmed, tradeService, liquidityService, cancellationToken, new EventPosition(index)); // whatever the transaction type: a processor that matches it must get a position
                        }
                        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                        {
                            throw;
                        }
                        catch (Exception exc)
                        {
                            failed.Add(index);
                            _logger.LogWarning(exc, "Error processing transaction {index} in block {block}", index, block.Block.Round);
                        }
                        prevTx2 = prevTx1;
                        prevTx1 = currTx;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to process block {round}", block.Block?.Round);
                failed.Add(0); // position 0 = the block as a whole
            }
            return failed;
        }

        /// <summary>
        /// False for an "event" that names a pool address which cannot be the escrow of the called application
        /// (<see cref="Processors.Pool.PoolAddressValidator"/>). The processors are selected by the first application
        /// argument and several take the pool address from the receiver of the deposit, so
        /// [pay -> a real pool][call of any application with a swap selector] would otherwise be indexed, broadcast and
        /// charted as a trade of that real pool. Such an event is dropped before it is registered anywhere.
        /// This proves Biatec and Pact events only (the address must be the application's). A Tiny pool is a logic
        /// signature account: only the format of its address can be checked here, see issue #52.
        /// </summary>
        private bool IsEventOfItsPool(DEXProtocol protocol, string? poolAddress, ulong poolAppId, string topTxId)
        {
            var violation = Processors.Pool.PoolAddressValidator.GetViolation(protocol, poolAddress, poolAppId);
            if (violation == null) return true;
            // debug: anyone can produce these at will, they must not cost a log line per transaction while catching up
            _logger.LogDebug("Ignoring {protocol} event of application {poolAppId} in {topTxId}: {violation}", protocol, poolAppId, topTxId, violation);
            return false;
        }

        public async Task ProcessTransaction(
            Algorand.Algod.Model.Transactions.SignedTransaction current,
            Algorand.Algod.Model.Transactions.SignedTransaction? previous1,
            Algorand.Algod.Model.Transactions.SignedTransaction? previous2,
            Algorand.Algod.Model.Block? block,
            Digest? txGroup,
            string topTxId,
            Address trader,
            TxState tradeState,
            ITradeService tradeService,
            ILiquidityService liquidityService,
            CancellationToken cancellationToken,
            EventPosition? position = null
            )
        {

            if (current.Tx is Algorand.Algod.Model.Transactions.ApplicationNoopTransaction appCallTx)
            {
                if (appCallTx.ApplicationArgs.Count > 0)
                {
                    var firstAppArg = Convert.ToHexString(appCallTx.ApplicationArgs.First()).ToLower();
                    if (swapProcessors.TryGetValue(firstAppArg, out var swapProcessor))
                    {
                        var trade = swapProcessor.GetTrade(current, previous1, block, txGroup, topTxId, trader, tradeState);
                        if (trade != null && IsEventOfItsPool(trade.Protocol, trade.PoolAddress, trade.PoolAppId, topTxId))
                        {
                            if (position != null)
                            {
                                trade.TxnIndex = position.TxnIndex;
                                trade.EventIndex = position.NextEventIndex();
                            }
                            await tradeService.RegisterTrade(trade, cancellationToken);
                        }
                    }
                    if (liquidityProcessors.TryGetValue(firstAppArg, out var liquidityProcessor))
                    {
                        var liqUpdate = liquidityProcessor.GetLiquidityUpdate(current, previous1, previous2, block, txGroup, topTxId, trader, tradeState);
                        if (liqUpdate != null && IsEventOfItsPool(liqUpdate.Protocol, liqUpdate.PoolAddress, liqUpdate.PoolAppId, topTxId))
                        {
                            if (position != null)
                            {
                                liqUpdate.TxnIndex = position.TxnIndex;
                                liqUpdate.EventIndex = position.NextEventIndex();
                            }
                            await liquidityService.RegisterLiquidity(liqUpdate, cancellationToken);
                        }
                    }
                }
            }
            // inner tx is not null 

            Algorand.Algod.Model.Transactions.SignedTransaction? prevTx1 = null;
            Algorand.Algod.Model.Transactions.SignedTransaction? prevTx2 = null;
            if (current.Detail?.InnerTxns != null)
            {
                foreach (var currTx in current.Detail.InnerTxns)
                {
                    if (block != null) current.Tx.FillInParamsFromBlockHeader(block);
                    if (txGroup != null) current.Tx.Group = txGroup;
                    var txId = current.Tx.TxID();

                    await ProcessTransaction(currTx, prevTx1, prevTx2, block, current.Tx.Group, topTxId, trader, tradeState, tradeService, liquidityService, cancellationToken, position);
                    prevTx2 = prevTx1;
                    prevTx1 = currTx;
                }
            }
        }


    }
}
