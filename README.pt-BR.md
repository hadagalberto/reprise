# Reprise

O Reprise grava trocas HTTP em cassetes JSON e as reproduz em testes no .NET 10. Ele funciona com clientes que aceitam `HttpClient` ou `HttpMessageHandler`.

## Gravar e reproduzir um cassete

Adicione uma referência ao `Reprise` no projeto de testes .NET 10 e importe o namespace `Reprise`. Informe o caminho do cassete, um token de cancelamento e um `HttpMessageHandler` em `transport`. O exemplo grava com um transporte sintético que responde à URL de exemplo e depois reproduz a resposta salva em disco. Deixe `REPRISE_MODE` sem valor ao executar as duas etapas para que cada handler use o modo configurado.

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

Use a [integração com Microsoft.Extensions.AI](docs/extensions-ai.md) para chamadas tipadas de chat e embeddings. As [fixtures de xUnit v3, NUnit e MSTest](docs/test-frameworks.md) escolhem um cassete para cada caso de teste e registram falhas de correspondência. A [CLI local `reprise`](docs/cli.md) lista e exibe cassetes, verifica a ocultação de dados, remove gravações sem uso, valida versões e calcula o consumo.

## Compilar a partir do código-fonte

Use o SDK do .NET 10. Na raiz do repositório, `dotnet pack -c Release` gera os pacotes em `artifacts/packages` para uso local. O workflow manual **Pack dry run** gera os mesmos pacotes como artefatos do workflow. [Compilação, testes e verificação de formatação](CONTRIBUTING.md)
