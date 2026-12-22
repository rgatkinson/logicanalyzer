##
## This file is part of the libsigrokdecode project.
##
## Copyright (C) 2014 Daniel Elstner <daniel.kitta@gmail.com>
##
## This program is free software; you can redistribute it and/or modify
## it under the terms of the GNU General Public License as published by
## the Free Software Foundation; either version 3 of the License, or
## (at your option) any later version.
##
## This program is distributed in the hope that it will be useful,
## but WITHOUT ANY WARRANTY; without even the implied warranty of
## MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
## GNU General Public License for more details.
##
## You should have received a copy of the GNU General Public License
## along with this program; if not, see <http://www.gnu.org/licenses/>.
##

'''
The Zilog Z80 is an 8-bit microprocessor compatible with the Intel 8080.

In addition to the 8-bit data bus, this decoder requires the input signals
/M1 (machine cycle), /RD (read) and /WR (write) to do its work. An explicit
clock signal is not required. However, the Z80 CPU clock may be used as
sampling clock, if applicable.

The other signals are optional:

/MREQ and /IORQ tell memory from I/O, and show interrupt acknowledge cycles.
Connect them to have interrupts, or T-states, shown correctly.

A0-A15, all of them, give the address of each machine cycle. Without them, an
NMI that arrives as a PUSH or RST opcode is fetched looks like that
instruction, and a reset of a halted CPU is not noticed.

CLK, sampled several times per clock cycle, gives each machine cycle's
T-states. "TW*" is a wait state the CPU adds itself, in I/O and interrupt
acknowledge cycles, and "TW" one that /WAIT asked for; /WAIT itself is not
needed. Internal operations show on no strobe, so their clocks are counted
in the machine cycle before them.

/BUSAK, if other devices take the bus, keeps their cycles from being decoded.
Clocks with the bus granted are shown as "TX", and not counted.

The opcode that a halted CPU fetches repeatedly, and the one it fetches and
ignores as it accepts an NMI, are not disassembled. A DD or FD prefix without
effect on the instruction after it is not shown.

Notes on the Z80 opcode format and descriptions of both documented and
"undocumented" opcodes are available here:

Details:
http://www.z80.info/decoding.htm
http://clrhome.org/table/
'''

from .pd import Decoder
