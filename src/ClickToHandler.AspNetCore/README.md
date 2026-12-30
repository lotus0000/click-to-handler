# ClickToHandler.AspNetCore

Development-only ASP.NET Core integration for [click-to-handler](https://github.com/lotus0000/click-to-handler) that exports recorded request, endpoint, controller action, Minimal API handler, Npgsql, and `HttpClient` spans to the local collector.

## Add it to your app

In your `.csproj` (Debug only):

```xml
<PackageReference Include="ClickToHandler.AspNetCore" Version="0.2.0" Condition="'$(Configuration)' == 'Debug'" />
```

In `Program.cs`:

```csharp
#if CLICK_TO_HANDLER
builder.AddClickToHandler();
#endif
```

Release builds contain none of it. If your Dockerfile runs `dotnet restore` before `dotnet publish -c Release --no-restore`, pass `-p:Configuration=Release` to `dotnet restore`.

Documentation and source: <https://github.com/lotus0000/click-to-handler>
