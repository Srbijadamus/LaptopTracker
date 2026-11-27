using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using LaptopTracker.Data;
using LaptopTracker.Helpers;

namespace LaptopTracker.Controllers
{
    public class SearchController : Controller
    {
        private readonly LaptopTrackerDbContext _context;

        public SearchController(LaptopTrackerDbContext context)
        {
            _context = context;
        }

        public async Task<IActionResult> Index(string? serialNumber, string? leaseFilter)
        {
            ViewData["SerialNumber"] = serialNumber;
            ViewData["LeaseFilter"]  = leaseFilter;
            if (string.IsNullOrWhiteSpace(serialNumber))
            {
                ViewData["LeaseCounts"] = new LeaseCounts();
                return View();
            }

            var sn = serialNumber.Trim().ToLower();
            var returns = await _context.ReturnDevices
                .Where(d => d.SerialNumber.ToLower() == sn).ToListAsync();
            var wic = await _context.WicStockDevices
                .Where(d => d.SerialNumber.ToLower() == sn).ToListAsync();
            var loaners = await _context.LoanerDevices
                .Where(d => d.SerialNumber.ToLower() == sn).ToListAsync();

            // Counts across all searched rows; loaners carry no lease end and count as "not set".
            ViewData["LeaseCounts"] = LeaseCounts.Compute(
                returns.Select(d => d.LeaseEndDatePlanned)
                    .Concat(wic.Select(d => d.LeaseEndDatePlanned))
                    .Concat(loaners.Select(_ => (DateTime?)null)));

            ViewData["ReturnResults"] = returns
                .Where(d => DateTimeHelper.MatchesLeaseFilter(d.LeaseEndDatePlanned, leaseFilter)).ToList();
            ViewData["WicResults"] = wic
                .Where(d => DateTimeHelper.MatchesLeaseFilter(d.LeaseEndDatePlanned, leaseFilter)).ToList();
            ViewData["LoanerResults"] = loaners
                .Where(_ => DateTimeHelper.MatchesLeaseFilter(null, leaseFilter)).ToList();

            return View();
        }
    }
}
