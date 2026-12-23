# Dev-only PostgreSQL image: PostGIS (for VmsMap) plus pgvector (for VmsAnalyticsSingleton's
# detection_embeddings). The production/standalone image lives in ../ta_install.
FROM postgis/postgis:latest

RUN apt-get update \
 && apt-get install -y --no-install-recommends \
      "postgresql-$(pg_config --version | sed -E 's/^PostgreSQL ([0-9]+).*/\1/')-pgvector" \
 && rm -rf /var/lib/apt/lists/*
