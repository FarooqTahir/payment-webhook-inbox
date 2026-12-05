FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /src
COPY src/WebhookInbox.Api/WebhookInbox.Api.csproj src/WebhookInbox.Api/
RUN dotnet restore src/WebhookInbox.Api/WebhookInbox.Api.csproj
COPY src/ src/
RUN dotnet publish src/WebhookInbox.Api/WebhookInbox.Api.csproj -c Release -o /app --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0
WORKDIR /app
COPY --from=build /app .
ENV ASPNETCORE_HTTP_PORTS=8080
ENV Inbox__Path=/data/inbox
EXPOSE 8080
USER root
RUN mkdir -p /data/inbox && chown -R app:app /data
USER app
ENTRYPOINT ["dotnet", "WebhookInbox.Api.dll"]
