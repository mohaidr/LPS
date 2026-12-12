// PlansController.cs
using AutoMapper;
using LPS.Domain;
using LPS.Domain.Common.Interfaces;
using Microsoft.AspNetCore.Mvc;
using LPS.Infrastructure.Entity;
using LPS.UI.Common.DTOs;

namespace Apis.Controllers
{
    [ApiController]
    [Route("api/plans")]
    [Produces("application/json")]
    public class PlansController(IRuntimeEntityRegistryService runtimeEntityRegistryService, IMapper mapper) : ControllerBase
    {
        private readonly IRuntimeEntityRegistryService _runtimeEntityRegistryService = runtimeEntityRegistryService;
        private readonly IMapper _mapper = mapper;

        // GET /api/plans
        [HttpGet]
        public IActionResult GetAll()
            => Ok(_mapper.Map<IEnumerable<PlanDto>>(_runtimeEntityRegistryService.Query<Plan>()));

        // GET /api/plans/{planId}
        [HttpGet("{planId:guid}")]
        public IActionResult GetById(Guid planId)
        {
            var plan = _runtimeEntityRegistryService.Get<Plan>(planId);
            return plan is null ? NotFound() : Ok(_mapper.Map<PlanDto>(plan));
        }
    }
}