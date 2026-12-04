# Client IP behind the Hetzner load balancer

The API's rate limiter partitions anonymous traffic **per client IP**: `/api/asset/image/*`, `/api/coingecko/*`,
and everything else without a valid ARC-14 token (see `Middleware/ApiRateLimitPartitioner.cs` and
`AppConfiguration.RateLimit`). That only works per visitor if the visitor's real address reaches the pod.

## Request path

```
browser ──TCP──▶ Hetzner Load Balancer ──TCP──▶ ingress-nginx ──HTTP──▶ API pod (ClusterIP Service)
```

- The API runs `UseForwardedHeaders` with `ForwardLimit = 1` and cleared `KnownProxies`/`KnownIPNetworks`. It takes
  the **right-most** `X-Forwarded-For` entry, which ingress-nginx sets to its own `$remote_addr`.
- In TCP mode the Hetzner LB **does not preserve the source address**. Without proxy protocol, ingress-nginx's
  `$remote_addr` would be the LB's address, so every visitor would reach the API as the same IP and share **one**
  bucket.
- **Status: verified, client IP lost (2026-12-04, #47).** `/api/diagnostics/client-ip` on stage returned
  `188.34.137.167` (the address `de-4.biatec.io` resolves to) for a caller whose public IP was `89.233.144.62`.
  Every per-IP bucket is therefore site-wide. The Algorand mainnet and Voi production APIs resolve to the same
  address (same LB / ingress), so the same applies there. Interim: the anonymous (600/min) and image (20000/min) defaults are
  sized for one shared bucket. Lower them again once the fix below is in place and verified.
- Besides proxy protocol, `externalTrafficPolicy: Cluster` on the ingress controller Service also SNATs the client
  address to a node IP. If the LB targets nodes directly, `externalTrafficPolicy: Local` is the alternative fix.

If the check shows the LB address, raising `ForwardLimit` or trusting `X-Forwarded-For` from the client does not fix it: the address is already lost
at the LB. It would also let any client pick its own rate limit bucket by sending a fake header.

## Fix: enable proxy protocol on both sides together

Enabling it on only one side breaks every request: nginx either rejects the plain connection or treats the proxy
header as garbage. Apply both changes in one step.

1. **Hetzner LB → proxy protocol on.**
   - If the LB is managed by hcloud-cloud-controller-manager, annotate the ingress-nginx controller Service:
     ```yaml
     metadata:
       annotations:
         load-balancer.hetzner.cloud/uses-proxyprotocol: "true"
     ```
   - If the LB was created by hand in the Hetzner console, open *Load Balancer → Services* and enable **Proxy
     Protocol** on the 80 and 443 services.
2. **ingress-nginx → accept it.** In the controller ConfigMap (usually `ingress-nginx-controller` in namespace
   `ingress-nginx`):
   ```yaml
   data:
     use-proxy-protocol: "true"
   ```
   nginx then takes `$remote_addr` from the proxy-protocol header and forwards the real client IP in
   `X-Forwarded-For`, which the API already reads. No app change is needed.

Note: in-cluster callers that connect to the controller Service directly (not through the LB) would then also have
to speak proxy protocol. Route them to the backend Service instead.

## Verify

`GET /api/diagnostics/client-ip` (anonymous, not in Swagger) echoes the address the API resolved:

```sh
curl https://api.algorand.scan.biatec.io/api/diagnostics/client-ip
# {"clientIp":"<your public IP>"}
```

Run it from two different networks (e.g. office and phone hotspot). If each shows its own public IP, per-client
buckets work. If both show the same private/LB address, the client IP is still lost.

Requests rejected with `429` are logged (sampled: at most one line per 10 s, with a count of the suppressed ones) as
`Rate limit exceeded for {Path} from {ClientIp} (proxy peer: ..., unconsumed X-Forwarded-For: ...)` under the
`AVMTradeReporter.RateLimit` category. `ClientIp` is the address the buckets use. `proxy peer` is the ingress-nginx
pod and is expected to be private. If `ClientIp` is the same private/LB address for every rejection, the client IP
is lost.
