FROM mcr.microsoft.com/dotnet/sdk:10.0 AS build
WORKDIR /app
COPY WonderfulCompany.Lsms.Web/WonderfulCompany.Lsms.Web.csproj WonderfulCompany.Lsms.Web/
RUN dotnet restore WonderfulCompany.Lsms.Web/WonderfulCompany.Lsms.Web.csproj
COPY WonderfulCompany.Lsms.Web/ WonderfulCompany.Lsms.Web/
RUN dotnet publish WonderfulCompany.Lsms.Web/WonderfulCompany.Lsms.Web.csproj -c Release -o /out --no-restore

FROM mcr.microsoft.com/dotnet/aspnet:10.0 AS runtime
WORKDIR /app
COPY --from=build /out .
ENV ASPNETCORE_URLS=http://+:8080
EXPOSE 8080
ENTRYPOINT ["dotnet", "WonderfulCompany.Lsms.Web.dll"]
