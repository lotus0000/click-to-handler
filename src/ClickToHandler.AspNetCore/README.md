# ClickToHandler.AspNetCore

**Click a button in your React app. See the request, the ASP.NET Core handler and the database calls it ran. Open the source in your editor, or ask your coding agent why it failed.**

![A click on "Create Order" in a small shop, and next to it the recorded steps: the request, the endpoint, the handler and three database calls. A click on the handler shows its source.](https://raw.githubusercontent.com/lotus0000/click-to-handler/main/docs/images/demo.gif)

Development-only ASP.NET Core integration for [click-to-handler](https://github.com/lotus0000/click-to-handler) (.NET 10 or newer). Exports recorded request, endpoint, controller action, Minimal API handler, Npgsql, and `HttpClient` spans to the local collector.

## Add it to your app

In your `.csproj` (Debug only):

```xml
<PackageReference Include="ClickToHandler.AspNetCore" Version="0.2.0" Condition="'$(Configuration)' == 'Debug'" />
```

In `Program.cs`, before `builder.Build()`:

```csharp
#if CLICK_TO_HANDLER
builder.AddClickToHandler();
#endif
```

Release builds contain none of it. If your Dockerfile runs `dotnet restore` before `dotnet publish -c Release --no-restore`, pass `-p:Configuration=Release` to `dotnet restore`.

Documentation and source: <https://github.com/lotus0000/click-to-handler>
