using LPS.Domain.Common.Interfaces;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace LPS.Infrastructure.Entity
{
    /// <summary>
    /// Registers domain entities used at runtime and supports lookup by type and ID,
    /// querying, and removal.
    /// </summary>
    /// <remarks>
    /// Formerly <c>IEntityRepositoryService</c>. Renamed to clarify that callers use it
    /// to find existing run objects for execution, API reads, monitoring, and distributed
    /// lookups, not to load or save aggregates.
    /// </remarks>
    public interface IRuntimeEntityRegistryService
    {
        public void Add<T>(T entity) where T : IDomainEntity;
        public T? Get<T>(Guid id) where T : IDomainEntity;
        public bool Remove<T>(Guid id) where T : IDomainEntity;
        public IEnumerable<T> Query<T>(Func<T, bool>? predicate = null) where T : IDomainEntity;
    }
}
