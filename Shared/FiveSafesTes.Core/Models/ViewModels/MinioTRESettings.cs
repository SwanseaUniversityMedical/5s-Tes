using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace FiveSafesTes.Core.Models.ViewModels
{
    public class MinioTRESettings: MinioSettings
    {
        public string? WorkloadUrl { get; set; } // Needed when the Agent runs outside Docker.
    }
}
