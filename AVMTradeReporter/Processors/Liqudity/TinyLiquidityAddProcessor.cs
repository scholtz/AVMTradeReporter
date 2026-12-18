using Algorand;
using Algorand.Algod.Model.Transactions;
using AVM.ClientGenerator.Core;
using AVMTradeReporter.Model;
using AVMTradeReporter.Model.Data;
using AVMTradeReporter.Models.Data;
using AVMTradeReporter.Models.Data.Enums;
using AVMTradeReporter.Services;
using System.Diagnostics;
using System.Threading;

namespace AVMTradeReporter.Processors.Liqudity
{
    public class TinyLiquidityAddProcessor : ILiquidityProcessor
    {
        public string AppArg { get; set; } = "6164645f6c6971756964697479";

        private readonly ILogger<TransactionProcessor> _logger;
        public TinyLiquidityAddProcessor(ILogger<TransactionProcessor> logger)
        {
            _logger = logger;
        }
        public Liquidity? GetLiquidityUpdate(
            SignedTransaction current,
            SignedTransaction? previous1,
            SignedTransaction? previous2,
            Algorand.Algod.Model.Block? block,
            Digest? txGroup,
            string topTxId,
            Address liqudityProvider,
            TxState tradeState
            )
        {
            if (current.Tx is ApplicationNoopTransaction appCallTx)
            {
                if (previous1 == null)
                {
                    // This is the first transaction, no previous transaction to compare with.
                    return null;
                }
                if (previous2 == null)
                {
                    // This is the first transaction, no previous transaction to compare with.
                    return null;
                }
                ulong assetAId = 0;
                ulong assetAAmount = 0;
                Address? poolAddress = null;
                if (previous2.Tx is AssetTransferTransaction inAssetTransferTxA)
                {
                    assetAId = inAssetTransferTxA.XferAsset;
                    assetAAmount = inAssetTransferTxA.AssetAmount;
                    poolAddress = inAssetTransferTxA.AssetReceiver;
                }
                if (previous2.Tx is PaymentTransaction inPayTransferTxA)
                {
                    assetAAmount = inPayTransferTxA.Amount ?? 0;
                    poolAddress = inPayTransferTxA.Receiver;
                }
                if (poolAddress is null) return null;

                ulong assetBId = 0;
                ulong assetBAmount = 0;
                if (previous1.Tx is AssetTransferTransaction inAssetTransferTxB)
                {
                    assetBId = inAssetTransferTxB.XferAsset;
                    assetBAmount = inAssetTransferTxB.AssetAmount;
                    if (poolAddress != inAssetTransferTxB.AssetReceiver) return null;
                }
                if (previous1.Tx is PaymentTransaction inPayTransferTxB)
                {
                    assetBAmount = inPayTransferTxB.Amount ?? 0;
                    if (poolAddress != inPayTransferTxB.Receiver) return null;
                }

                ulong assetLPId = 0;
                ulong assetLPAmount = 0;
                var inner = current.Detail?.InnerTxns?.Skip(1).FirstOrDefault()?.Tx;
                if (inner is AssetTransferTransaction outAssetTransferTx)
                {
                    assetLPId = outAssetTransferTx.XferAsset;
                    assetLPAmount = outAssetTransferTx.AssetAmount;
                }
                if (assetLPId == assetAId || assetLPId == assetBId)
                {
                    return null;
                }
                if (block != null) current.Tx.FillInParamsFromBlockHeader(block);
                //var inner2 = current.Detail.InnerTxns.Skip(1).FirstOrDefault()?.Tx;
                //if (inner2 is AssetTransferTransaction outAssetTransferTx2)
                //{
                //    // reduce input by the returned a or b tokens
                //    if (assetAId == outAssetTransferTx2.XferAsset)
                //    {
                //        assetAAmount -= outAssetTransferTx2.AssetAmount;
                //    }
                //    else if (assetBId == outAssetTransferTx2.XferAsset)
                //    {
                //        assetBAmount -= outAssetTransferTx2.AssetAmount;
                //    }
                //}
                //if (inner2 is PaymentTransaction outPayTransferTx2)
                //{
                //    // reduce input by the returned a or b tokens
                //    if (assetAId == 0)
                //    {
                //        assetAAmount -= outPayTransferTx2.Amount ?? 0;
                //    }
                //    else if (assetBId == 0)
                //    {
                //        assetBAmount -= outPayTransferTx2.Amount ?? 0;
                //    }
                //}

                ulong A = 0, B = 0, L = 0;

                var AItem = current.Detail?.LocalDelta?.SelectMany(k => k.Value)?.FirstOrDefault(kv => kv.Key.ToString() == "asset_1_reserves");
                if (AItem != null && AItem.Value.Value != null)
                {
                    A = Convert.ToUInt64(AItem.Value.Value.Uint64);
                }
                var BItem = current.Detail?.LocalDelta?.SelectMany(k => k.Value)?.FirstOrDefault(kv => kv.Key.ToString() == "asset_2_reserves");
                if (BItem != null && BItem.Value.Value != null)
                {
                    B = Convert.ToUInt64(BItem.Value.Value.Uint64);
                }

                ulong? AF = null;
                var AFItem = current.Detail?.LocalDelta?.SelectMany(k => k.Value)?.FirstOrDefault(kv => kv.Key.ToString() == "asset_1_protocol_fees");
                if (AFItem != null && AFItem.Value.Value != null)
                {
                    AF = Convert.ToUInt64(AFItem.Value.Value.Uint64);
                }

                ulong? BF = null;
                var BFItem = current.Detail?.LocalDelta?.SelectMany(k => k.Value)?.FirstOrDefault(kv => kv.Key.ToString() == "asset_2_protocol_fees");
                if (BFItem != null && BFItem.Value.Value != null)
                {
                    BF = Convert.ToUInt64(BFItem.Value.Value.Uint64);
                }

                if (poolAddress is null) return null;
                return new Liquidity
                {
                    Direction = LiquidityDirection.DepositLiquidity,
                    AssetIdA = assetAId,
                    AssetIdB = assetBId,
                    AssetIdLP = assetLPId,
                    AssetAmountA = assetAAmount,
                    AssetAmountB = assetBAmount,
                    AssetAmountLP = assetLPAmount,
                    TxId = AVMTradeReporter.Services.TxIds.Of(current.Tx),
                    BlockId = block?.Round ?? 0,
                    TxGroup = Convert.ToBase64String(current.Tx.Group.Bytes),
                    Timestamp = DateTimeOffset.FromUnixTimeSeconds(Convert.ToInt64(block?.Timestamp ?? 0)),
                    Protocol = DEXProtocol.Tiny,
                    PoolAddress = poolAddress.EncodeAsString(),
                    PoolAppId = appCallTx.ApplicationId ?? 0,
                    TopTxId = topTxId,
                    LiquidityProvider = liqudityProvider.EncodeAsString(),
                    TxState = tradeState,
                    A = A,
                    B = B,
                    L = L,
                    AF = AF,
                    BF = BF,
                };
            }
            return null;
        }
    }
}
