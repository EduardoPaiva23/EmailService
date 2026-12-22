using EmailService.API.Controllers;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace EmailService.IntegrationTests.Api;

/// <summary>Sobe a API real em memória apontando para o SQL Server do Testcontainers.</summary>
/// <remarks>
/// O parâmetro de tipo só serve para localizar o assembly da API. Não é
/// <c>Program</c> porque o Worker, com o SDK Web, também tem uma classe
/// <c>Program</c> pública, e o nome ficaria ambíguo.
/// </remarks>
public sealed class EmailApiFactory(string connectionString) : WebApplicationFactory<EmailsController>
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Fora de Development: não roda o seed nem lê User Secrets.
        builder.UseEnvironment("Testing");
        builder.UseSetting("ConnectionStrings:EmailServiceDb", connectionString);
    }
}
