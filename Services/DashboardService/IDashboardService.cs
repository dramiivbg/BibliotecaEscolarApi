using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MiApi.Dtos;

namespace MiApi.Services.DashboardService
{
    public interface IDashboardService
    {
        Task<IEnumerable<BookReservationDto>> BooksReservations();
        
    }
}