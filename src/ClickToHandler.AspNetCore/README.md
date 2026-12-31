# ClickToHandler.AspNetCore

**Click a button in your React app. See the request, the ASP.NET Core handler and the database calls it ran. Open the source in your editor, or ask your coding agent why it failed.**

![A click on "Create Order" in a small shop shows the request, the endpoint, the handler, three database calls and the handler's source. A second click on "Create Order (out of stock)" shows the failing steps, the exception and the line that threw it, with the pointer resting on "Open in VS Code".](https://raw.githubusercontent.com/lotus0000/click-to-handler/main/docs/images/demo.gif)

Development-only ASP.NET Core integration for [click-to-handler](https://github.com/lotus0000/click-to-handler) (.NET 10 or newer). Exports recorded request, endpoint, controller action, Minimal API handler, database, and `HttpClient` spans to the local collector. Database calls: PostgreSQL, SQL Server and MySQL directly; SQLite and others through EF Core.

## Add it to your app

In your `.csproj` (Debug only):

```xml
<ItemGroup>
  <PackageReference Include="ClickToHandler.AspNetCore" Version="0.3.0" Condition="'$(Configuration)' == 'Debug'" />
</ItemGroup>
```

If your solution keeps versions in `Directory.Packages.props`, put `<PackageVersion Include="ClickToHandler.AspNetCore" Version="0.3.0" />` there and leave `Version` out of the line above.

In `Program.cs`, before `builder.Build()`:

```csharp
#if CLICK_TO_HANDLER
builder.AddClickToHandler();
#endif
```

Release builds contain none of it. If your Dockerfile runs `dotnet restore` before `dotnet publish -c Release --no-restore`, pass `-p:Configuration=Release` to `dotnet restore`.

Documentation and source: <https://github.com/lotus0000/click-to-handler>
