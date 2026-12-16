# Dashboard server image, for linjack (192.168.40.244). Optional: the systemd install in
# deploy/README.md still works. Secrets come from the env file at run time (see compose.yaml),
# never from the image.

FROM python:3.12-slim-bookworm

ENV PYTHONDONTWRITEBYTECODE=1 \
    PYTHONUNBUFFERED=1 \
    PIP_NO_CACHE_DIR=1 \
    PIP_DISABLE_PIP_VERSION_CHECK=1

RUN apt-get update && apt-get install -y --no-install-recommends tzdata \
    && rm -rf /var/lib/apt/lists/* \
    && groupadd --system --gid 10001 dashboard \
    && useradd --system --uid 10001 --gid 10001 --home-dir /app --shell /usr/sbin/nologin dashboard

WORKDIR /app
COPY requirements.txt ./
RUN pip install -r requirements.txt

COPY api_server/ ./
RUN mkdir /data && chown dashboard /data

# Listen on all interfaces inside the container; compose publishes the port on 127.0.0.1 only,
# so the host nginx stays the single entry point.
ENV DASHBOARD_BIND=0.0.0.0 \
    DASHBOARD_PORT=5000 \
    DASHBOARD_DATA_DIR=/data

USER dashboard
VOLUME ["/data"]
EXPOSE 5000

# /health/live checks the Flask process only (never calls the C# API or SQL Server).
HEALTHCHECK --interval=30s --timeout=10s --start-period=15s --retries=3 \
    CMD ["python", "-c", "import urllib.request; urllib.request.urlopen('http://127.0.0.1:5000/health/live', timeout=5)"]

CMD ["python", "api_server.py"]
