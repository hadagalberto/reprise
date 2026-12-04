# Reprise

O Reprise grava trocas HTTP em cassetes JSON e as reproduz em testes no .NET 10. Ele funciona com clientes que aceitam `HttpClient` ou `HttpMessageHandler`.

## Reproduzir um cassete

Informe o caminho de um cassete existente e envie a requisição esperada pelo teste.

```csharp
using var handler = new RepriseHandler(cassettePath, new RepriseOptions
{
    Mode = RepriseMode.Replay,
});
using var client = new HttpClient(handler);
using var response = await client.GetAsync("https://api.example.test/v1", cancellationToken);
string text = await response.Content.ReadAsStringAsync(cancellationToken);
```

Use `Record` com um provedor sintético para criar um cassete. Em seguida, use um novo handler em modo `Replay` para executar o teste offline. Use um arquivo por teste. Os modos, as regras de correspondência e o formato estão na [documentação dos cassetes](docs/cassettes.md).

O Reprise oculta cabeçalhos e parâmetros de consulta que costumam conter credenciais. Configure regras para os segredos no corpo das mensagens. [Ocultação de dados e limitações conhecidas](docs/redaction.md)

Selecione um [perfil de provedor](docs/providers.md) para ajustar a correspondência das requisições. Use a [temporização de streams](docs/cassettes.md#stream-timing) para reproduzir as pausas gravadas.

Use a [integração com Microsoft.Extensions.AI](docs/extensions-ai.md) para chamadas tipadas de chat e embeddings. As [fixtures de xUnit v3, NUnit e MSTest](docs/test-frameworks.md) escolhem um cassete para cada caso de teste e registram falhas de correspondência. A [CLI local `reprise`](docs/cli.md) lista e exibe cassetes, verifica a ocultação de dados, remove gravações sem uso, valida versões e calcula o consumo.
