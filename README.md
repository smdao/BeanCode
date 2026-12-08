# BeanCode

A terminal coding agent and the .NET 10 library it is built on, for any OpenAI-compatible server (LM Studio, Ollama, vLLM,
OpenAI) or Apple Intelligence on macOS.

**Start with [BeanCode/README.md](BeanCode/README.md)**: installing, choosing a model, using it, and using it as a library
(including from a .NET MAUI app).

## What is here

| Folder | What |
|---|---|
| [`BeanCode`](BeanCode/README.md) | The product (`BeanCode.sln`): command line, shell tool and harness library |
| `BeanCode.Tests` | Its xUnit tests |
| [`BeanCode.Distribution`](BeanCode.Distribution/README.md) | npm packages and the [TypeScript SDK](BeanCode.Distribution/packages/sdk/README.md) |
| [`BeanCode.Installation`](BeanCode.Installation/README.md) | The macOS `.pkg` installer |

## Build and test

You need the .NET 10 SDK. No model server is needed for the tests.

```bash
cd BeanCode
dotnet test ../BeanCode.Tests/BeanCode.Tests.csproj -p:BeanCodeCliBuild=true
```

## License

[MIT](LICENSE)
