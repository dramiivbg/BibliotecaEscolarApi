using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MiApi.Data;
using MiApi.Dtos;
using MiApi.Models;
using MiApi.Repositories;
using MiApi.Services.BookService;
using MiApi.Services.ReservationService;
using Microsoft.EntityFrameworkCore;

namespace MiApi.Services.DashboardService
{
    public class DashboardService : IDashboardService
    {


        private  readonly AppDbContext _context;

        public DashboardService(AppDbContext context)
        {
            _context = context;
        }
        public async Task<IEnumerable<BookReservationDto>> BooksReservations()
        {
            
            var books = await _context.Books.Include(b => b.Reservations).ToListAsync();

            return books.Select(book => new BookReservationDto
            {
                book = new BookDto
                {
                    Author = book.Author,
                    Description = book.Description,
                    Id = book.Id,
                    Pages = book.Pages,
                    PublishedDate = book.PublishedDate,
                    Stock = book.Stock,
                    Title = book.Title
                },
                reservations = book.Reservations.Select(reservation => new ReservationDto
                {
                    BookId = reservation.BookId,
                    DueDate = reservation.DueDate,
                    Id = reservation.Id,
                    IsReturned = reservation.IsReturned,
                    ReservationDate = reservation.ReservationDate,
                    UserId = reservation.UserId
                }).ToList(),
                QtyReservation = book.Reservations.Count()

            });


        }
    }
}