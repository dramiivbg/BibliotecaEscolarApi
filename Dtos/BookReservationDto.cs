using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;

namespace MiApi.Dtos
{
    public class BookReservationDto
    {
        public BookDto book { get; set;}

        public List<ReservationDto> reservations { get; set;}

        public int QtyReservation { get; set; }
    }
}