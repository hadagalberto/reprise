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

**Limitação conhecida** — Esta versão grava cabeçalhos, URLs e corpos como recebidos. Os cassetes e as mensagens de erro podem conter segredos ou dados pessoais. Grave apenas tráfego sintético.
