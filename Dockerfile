FROM docker.io/library/caddy:2.11.9-alpine@sha256:003a97808e781aa9f7e75cc2f43d34d461099031faf5e20faefb9f61126836f0 AS caddy
RUN cp /usr/bin/caddy /caddy-unprivileged

FROM maven:3.9.11-eclipse-temurin-17 AS build

WORKDIR /workspace
COPY pom.xml ./
RUN mvn -q -DskipTests dependency:go-offline
COPY src ./src
RUN mvn -q -DskipTests package

FROM eclipse-temurin:17-jre-jammy

RUN apt-get update \
    && apt-get install -y --no-install-recommends ca-certificates curl g++ \
    && rm -rf /var/lib/apt/lists/* \
    && useradd --system --uid 10001 --user-group --create-home --home-dir /home/dataforge dataforge \
    && mkdir -p /app /var/lib/dataforge/runtime \
    && install -d -m 0700 -o dataforge -g dataforge /var/lib/dataforge/gateway /var/lib/dataforge/gateway/data /var/lib/dataforge/gateway/config \
    && chown -R dataforge:dataforge /app /var/lib/dataforge /home/dataforge

WORKDIR /app
COPY --from=build --chown=dataforge:dataforge /workspace/target/data-forge-*.jar /app/dataforge.jar
COPY --from=caddy /caddy-unprivileged /usr/local/bin/caddy
COPY deploy/Caddyfile /etc/dataforge/Caddyfile

USER 10001:10001
EXPOSE 8080
ENTRYPOINT ["java", "-XX:MaxRAMPercentage=75", "-jar", "/app/dataforge.jar"]
