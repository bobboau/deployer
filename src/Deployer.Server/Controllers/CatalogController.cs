using Deployer.Core;
using Deployer.Shared;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Deployer.Server.Controllers;

/// <summary>Tells the UI which providers, credential types and step types are installed, and what each needs.</summary>
[ApiController, Route("api/catalog")]
public sealed class CatalogController(ProviderRegistry registry) : ControllerBase
{
    [HttpGet, Authorize]
    public CatalogDto Get() => registry.Catalog;
}
