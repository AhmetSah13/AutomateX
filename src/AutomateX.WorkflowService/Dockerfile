# Build context: repository root
FROM mcr.microsoft.com/dotnet/sdk:10.0.404 AS build
WORKDIR /repo
COPY global.json Directory.Build.props Directory.Packages.props ./
COPY src/AutomateX.Common/*.csproj src/AutomateX.Common/
COPY src/AutomateX.WorkflowService/*.csproj src/AutomateX.WorkflowService/
RUN dotnet restore src/AutomateX.WorkflowService
COPY src/Protos/ src/Protos/
COPY src/AutomateX.Common/ src/AutomateX.Common/
COPY src/AutomateX.WorkflowService/ src/AutomateX.WorkflowService/
RUN dotnet publish src/AutomateX.WorkflowService -c Release --no-restore -o /app

FROM mcr.microsoft.com/dotnet/aspnet:10.0.15
WORKDIR /app
COPY --from=build /app .
USER $APP_UID
EXPOSE 8080
ENTRYPOINT ["dotnet", "AutomateX.WorkflowService.dll"]
