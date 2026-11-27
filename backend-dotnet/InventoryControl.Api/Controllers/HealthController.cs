using InventoryControl.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace InventoryControl.Api.Controllers;

[ApiController]
[Route("api/[controller]")]
[AllowAnonymous]
public class HealthController : ControllerBase
{
    private readonly AppDbContext _context;

    public HealthController(AppDbContext context)
    {
        _context = context;
    }

    [HttpGet]
    public async Task<IActionResult> GetHealth()
    {
        try
        {
            // Testa se a conexão com o PostgreSQL está ativa e respondendo
            bool canConnect = await _context.Database.CanConnectAsync();

            if (canConnect)
            {
                return Ok(new
                {
                    status = "ok",
                    database = "online",
                    engine = "ASP.NET Core .NET 10 + PostgreSQL",
                    timestamp = DateTime.UtcNow
                });
            }

            return StatusCode(503, new
            {
                status = "error",
                database = "offline",
                message = "Não foi possível conectar ao PostgreSQL."
            });
        }
        catch
        {
            return StatusCode(500, new
            {
                status = "error",
                database = "offline",
                message = "Não foi possível verificar a conexão com o banco."
            });
        }
    }
}

