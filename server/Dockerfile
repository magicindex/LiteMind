# ===================================================================
# LiteMind — Docker 镜像（Go 服务端）
# 多阶段构建：第一阶段编译二进制，第二阶段放入干净的 Alpine
# 基础镜像使用华为云镜像加速（国内 Docker Hub 代理不稳定）
# ===================================================================

FROM swr.cn-north-4.myhuaweicloud.com/ddn-k8s/docker.io/golang:1.22-alpine AS builder
WORKDIR /src

# 全部源码（零外部依赖，go mod download 不需要）
COPY . .

# CGO 关闭 → 纯静态，alpine 也能直接跑
# -trimpath 去路径，-s -w 去符号表/调试信息
ARG VERSION=0.1.14
RUN CGO_ENABLED=0 GOOS=linux GOARCH=amd64 \
    go build -trimpath -ldflags="-s -w -X main.appVersion=${VERSION}" \
    -o /out/litemind-server .

# ---------- 阶段 2: 运行 ----------
FROM swr.cn-north-4.myhuaweicloud.com/ddn-k8s/docker.io/alpine:3.19
# 换阿里云 apk 镜像（国内 dl-cdn.alpinelinux.org 被墙）
RUN sed -i 's/dl-cdn.alpinelinux.org/mirrors.aliyun.com/g' /etc/apk/repositories \
    && apk add --no-cache ca-certificates tzdata \
    && adduser -D -u 1000 litemind

WORKDIR /app
COPY --from=builder /out/litemind-server /app/litemind-server
RUN chmod +x /app/litemind-server \
    && mkdir -p /data/client \
    && chown -R litemind:litemind /app /data

USER litemind

ENV LITEMIND_DATA=/data \
    LITEMIND_PORT=7801 \
    # 客户端不打入镜像，统一在线拉取到持久化数据卷
    LITEMIND_CLIENT_DIR=/data/client

EXPOSE 7801
VOLUME ["/data"]

HEALTHCHECK --interval=30s --timeout=5s --start-period=10s --retries=3 \
    CMD wget -qO- http://127.0.0.1:7801/api/health || exit 1

ENTRYPOINT ["/app/litemind-server"]
