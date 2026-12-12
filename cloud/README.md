# SpireStyleRecorder 云端匿名数据收集服务 (Cloudflare Workers + D1)

已部署线上地址：
- **Worker 入口**: `https://spire-style-telemetry.spire-style-hub.workers.dev`
- **D1 数据库**: `spire-style-telemetry` (`11991bc2-448b-4ac6-8ac2-f7767be9a6e2`, `apac`)

## 可用接口
- `GET /health`：检查服务状态与是否绑定 R2
- `POST /v1/runs`：接收匿名完赛对局摘要（支持 `Content-Encoding: gzip`，自动剥离 PII，按 `run_hash` 去重，每 IP 每小时限流 30 局）
- `GET /v1/stats?character=IRONCLAD&vanilla=1`：查看全服汇总胜率与分职业卡牌抓取率（缓存 5 分钟）
- `GET /v1/export?limit=200&offset=0&vanilla=1&outcome=VICTORY`：导出原始匿名对局 JSON（需设置 `ADMIN_TOKEN` Secret 并携带 `Authorization: Bearer <token>`）
- `POST /v1/frames`：预留的 AI 训练帧压缩包接口（在 Cloudflare 控制台开通 R2 并取消 `wrangler.jsonc` 中 `r2_buckets` 注释即可启用）

## 设置导出密码 (`ADMIN_TOKEN`)
在发布导出或下载全服训练数据时，先用 Wrangler 为 Worker 设置密钥（不要写进源码）：
```powershell
npx wrangler secret put ADMIN_TOKEN
```
之后即可携带 `Authorization: Bearer <你的密码>` 从 `/v1/export` 拉取全量数据。
