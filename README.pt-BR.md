# Reprise

[![NuGet RepriseHttp](https://img.shields.io/nuget/v/RepriseHttp.svg?label=RepriseHttp)](https://www.nuget.org/packages/RepriseHttp)
[![NuGet RepriseHttp.Cli](https://img.shields.io/nuget/v/RepriseHttp.Cli.svg?label=RepriseHttp.Cli)](https://www.nuget.org/packages/RepriseHttp.Cli)

O Reprise grava trocas HTTP em cassetes JSON e as reproduz em testes no .NET 10. Ele funciona com clientes que aceitam `HttpClient` ou `HttpMessageHandler`.

## Instalação

Os pacotes estão no NuGet com o prefixo `RepriseHttp`, porque o ID `Reprise` no nuget.org pertence a outro projeto. Os namespaces continuam `Reprise`, então o código mantém `using Reprise;`.

| Pacote | Instalação | Conteúdo |
| --- | --- | --- |
| [`RepriseHttp`](https://www.nuget.org/packages/RepriseHttp) | `dotnet add package RepriseHttp` | Handler HTTP, cassetes, correspondência e ocultação de dados |
| [`RepriseHttp.Xunit`](https://www.nuget.org/packages/RepriseHttp.Xunit) | `dotnet add package RepriseHttp.Xunit` | Fixtures de cassete por teste para xUnit v3 |
| [`RepriseHttp.NUnit`](https://www.nuget.org/packages/RepriseHttp.NUnit) | `dotnet add package RepriseHttp.NUnit` | Fixtures de cassete por teste para NUnit |
| [`RepriseHttp.MSTest`](https://www.nuget.org/packages/RepriseHttp.MSTest) | `dotnet add package RepriseHttp.MSTest` | Fixtures de cassete por teste para MSTest |
| [`RepriseHttp.Extensions.AI`](https://www.nuget.org/packages/RepriseHttp.Extensions.AI) | `dotnet add package RepriseHttp.Extensions.AI` | Gravação de chat e embeddings do Microsoft.Extensions.AI |
| [`RepriseHttp.Cli`](https://www.nuget.org/packages/RepriseHttp.Cli) | `dotnet tool install --global RepriseHttp.Cli` | O comando `reprise` |

## Gravar e reproduzir um cassete

Adicione o pacote `RepriseHttp` ao projeto de testes .NET 10 e importe o namespace `Reprise`. Informe o caminho do cassete, um token de cancelamento e um `HttpMessageHandler` em `transport`. O exemplo grava com um transporte sintético que responde à URL de exemplo e depois reproduz a resposta salva em disco. Deixe `REPRISE_MODE` sem valor ao executar as duas etapas para que cada handler use o modo configurado.

```csharp
var endpoint = new Uri("https://api.example.test/v1");
using (var recorder = new RepriseHandler(cassettePath, new RepriseOptions { Mode = RepriseMode.Record })
{
    InnerHandler = transport,
})
using (var live = new HttpClient(recorder))
using (var recorded = await live.GetAsync(endpoint, cancellationToken))
{
    recorded.EnsureSuccessStatusCode();
}

using var handler = new RepriseHandler(cassettePath, new RepriseOptions
{
    Mode = RepriseMode.Replay,
});
using var client = new HttpClient(handler);
using var response = await client.GetAsync(endpoint, cancellationToken);
string text = await response.Content.ReadAsStringAsync(cancellationToken);
```

Crie o cassete uma vez e execute a suíte com o trecho de reprodução. Use um arquivo por teste. Para gravar pela rede, use o endpoint do provedor e omita `InnerHandler` para usar o transporte HTTP padrão. [Modos e formato dos cassetes](docs/cassettes.md), [Correspondência de requisições](docs/matching.md)

O Reprise oculta cabeçalhos e parâmetros de consulta que costumam conter credenciais. Configure regras para os segredos no corpo das mensagens. [Ocultação de dados e limitações conhecidas](docs/redaction.md)

Selecione um [perfil de provedor](docs/providers.md) para ajustar a correspondência das requisições. Use a [temporização de streams](docs/cassettes.md#stream-timing) para reproduzir as pausas gravadas.

Use a [integração com Microsoft.Extensions.AI](docs/extensions-ai.md) para chamadas tipadas de chat e embeddings. As [fixtures de xUnit v3, NUnit e MSTest](docs/test-frameworks.md) escolhem um cassete para cada caso de teste e registram falhas de correspondência. A [CLI `reprise`](docs/cli.md) lista e exibe cassetes, verifica a ocultação de dados, remove gravações sem uso, valida versões e calcula o consumo.

## Compilar a partir do código-fonte

Use o SDK do .NET 10. Na raiz do repositório, `dotnet pack -c Release` gera os pacotes em `artifacts/packages`, que podem ser usados como fonte local de pacotes para testar mudanças ainda não publicadas. O workflow manual **Pack dry run** gera os mesmos pacotes como artefatos do workflow. As versões são publicadas no NuGet somente pelo [workflow de release](.github/workflows/release.yml), quando uma tag `v*` é enviada. [Compilação, testes e verificação de formatação](CONTRIBUTING.md)

## Licença

MIT. Veja [LICENSE](LICENSE).
