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

import sigrokdecode as srd
from functools import reduce
from .tables import instr_table_by_prefix, main_instructions
import string

class Ann:
    ADDR, MEMRD, MEMWR, IORD, IOWR, INSTR, ROP, WOP, WARN, INT, HALTED, \
        MCYCLE, TSTATE, TWAIT, TBUS = range(15)
class Row:
    ADDRBUS, DATABUS, INSTRUCTIONS, OPERANDS, WARNINGS, MCYCLES, \
        TSTATES = range(7)
class Pin:
    D0, D7 = 0, 7
    M1, RD, WR, MREQ, IORQ = range(8, 13)
    A0, A15 = 13, 28
    CLK, BUSAK = 29, 30
class Cycle:
    NONE, MEMRD, MEMWR, IORD, IOWR, FETCH, INTACK = range(7)

# Provide custom format type 'H' for hexadecimal output
# with leading decimal digit (assembler syntax).
class AsmFormatter(string.Formatter):
    def format_field(self, value, format_spec):
        if format_spec.endswith('H'):
            result = format(value, format_spec[:-1] + 'X')
            return result if result[0] in string.digits else '0' + result
        else:
            return format(value, format_spec)

formatter = AsmFormatter()

ann_data_cycle_map = {
    Cycle.MEMRD:  Ann.MEMRD,
    Cycle.MEMWR:  Ann.MEMWR,
    Cycle.IORD:   Ann.IORD,
    Cycle.IOWR:   Ann.IOWR,
    Cycle.FETCH:  Ann.MEMRD,
    Cycle.INTACK: Ann.IORD,
}

# How many machine cycles after the current one the disassembly looks at, to
# recognize interrupts: IM 2's two writes and two reads.
LOOKAHEAD = 4

# PUSH and RST: the opcodes whose fetch is followed by two writes.
push_opcodes = (0xC5, 0xD5, 0xE5, 0xF5,
                0xC7, 0xCF, 0xD7, 0xDF, 0xE7, 0xEF, 0xF7, 0xFF)

NMI_HANDLER = 0x0066
IM1_HANDLER = 0x0038

# Names of the machine cycles, long and short, and how many wait states the
# CPU itself adds to each.
mcycle_info = {
    Cycle.FETCH:  ('Opcode fetch',  'M1',  0),
    Cycle.MEMRD:  ('Memory read',   'MR',  0),
    Cycle.MEMWR:  ('Memory write',  'MW',  0),
    Cycle.IORD:   ('I/O read',      'IOR', 1),
    Cycle.IOWR:   ('I/O write',     'IOW', 1),
    Cycle.INTACK: ('Interrupt acknowledge', 'INTA', 2),
}

def reduce_bus(bus):
    if 0xFF in bus:
        return None # unassigned bus channels
    else:
        return reduce(lambda a, b: (a << 1) | b, reversed(bus))

def signed_byte(byte):
    return byte if byte < 128 else byte - 256

class Decoder(srd.Decoder):
    api_version = 3
    id       = 'z80'
    name     = 'Z80'
    longname = 'Zilog Z80 CPU'
    desc     = 'Zilog Z80 microprocessor disassembly.'
    license  = 'gplv3+'
    inputs   = ['logic']
    outputs  = []
    tags     = ['Retro computing']
    channels = tuple({
            'id': 'd%d' % i,
            'name': 'D%d' % i,
            'desc': 'Data bus line %d' % i
            } for i in range(8)
    ) + (
        {'id': 'm1', 'name': '/M1', 'desc': 'Machine cycle 1'},
        {'id': 'rd', 'name': '/RD', 'desc': 'Memory or I/O read'},
        {'id': 'wr', 'name': '/WR', 'desc': 'Memory or I/O write'},
    )
    optional_channels = (
        {'id': 'mreq', 'name': '/MREQ', 'desc': 'Memory request'},
        {'id': 'iorq', 'name': '/IORQ', 'desc': 'I/O request'},
    ) + tuple({
        'id': 'a%d' % i,
        'name': 'A%d' % i,
        'desc': 'Address bus line %d' % i
        } for i in range(16)
    ) + (
        {'id': 'clk', 'name': 'CLK', 'desc': 'CPU clock, for T-states'},
        {'id': 'busak', 'name': '/BUSAK', 'desc': 'Bus acknowledge'},
    )
    annotations = (
        ('addr', 'Memory or I/O address'),
        ('memrd', 'Byte read from memory'),
        ('memwr', 'Byte written to memory'),
        ('iord', 'Byte read from I/O port'),
        ('iowr', 'Byte written to I/O port'),
        ('instr', 'Z80 CPU instruction'),
        ('rop', 'Value of input operand'),
        ('wop', 'Value of output operand'),
        ('warning', 'Warning'),
        ('int', 'Interrupt accepted'),
        ('halted', 'Fetch while halted'),
        ('mcycle', 'Machine cycle'),
        ('tstate', 'T-state'),
        ('twait', 'Wait state'),
        ('tbus', 'Clock with the bus granted'),
    )
    annotation_rows = (
        ('addrbus', 'Address bus', (Ann.ADDR,)),
        ('databus', 'Data bus', (Ann.MEMRD, Ann.MEMWR, Ann.IORD, Ann.IOWR)),
        ('instructions', 'Instructions', (Ann.INSTR, Ann.INT, Ann.HALTED)),
        ('operands', 'Operands', (Ann.ROP, Ann.WOP)),
        ('warnings', 'Warnings', (Ann.WARN,)),
        ('mcycles', 'Machine cycles', (Ann.MCYCLE,)),
        ('tstates', 'T-states', (Ann.TSTATE, Ann.TWAIT, Ann.TBUS)),
    )

    def __init__(self):
        self.reset()

    def reset(self):
        self.prev_cycle = Cycle.NONE
        self.op_state   = self.state_IDLE

    def start(self):
        self.out_ann    = self.register(srd.OUTPUT_ANN)
        self.bus_data   = None
        self.samplenum  = None
        self.addr_start = None
        self.data_start = None
        self.dasm_start = None
        self.pend_addr  = None
        self.pend_data  = None
        self.ann_data   = None
        self.ann_dasm   = None
        self.prev_cycle = Cycle.NONE
        self.op_state   = self.state_IDLE
        self.instr_len  = 0
        # The machine cycles seen, but not yet disassembled: (cycle, address,
        # data, last sample). The current one is taken off into self.cycle etc.
        self.pending    = []
        self.cycle      = Cycle.NONE
        self.cycle_addr = None
        self.cycle_data = None
        self.cycle_end  = None
        self.last_data  = None
        self.int_mode   = None  # Not known until an IM instruction is seen
        self.int_prefix = ''
        self.halted     = False
        self.halt_addr  = None
        # T-states: the clock's rising edges since the current machine cycle
        # began, those of them with the bus granted, and the edges before /M1
        # and /MREQ last fell.
        self.rises      = []
        self.granted    = set()
        self.prev_clk   = None
        self.prev_m1    = None
        self.prev_mreq  = None
        self.m1_rise    = None
        self.mreq_rise  = None
        self.timing     = None  # (cycle, rising edge of T1, that of T3)

    def decode(self):
        try:
            self.decode_samples()
        except EOFError:
            self.flush()
            raise

    def decode_samples(self):
        while True:
            # TODO: Come up with more appropriate self.wait() conditions.
            pins = self.wait()
            self.on_clock(pins)
            cycle = Cycle.NONE
            if pins[Pin.MREQ] != 1: # default to asserted
                if pins[Pin.RD] == 0:
                    cycle = Cycle.FETCH if pins[Pin.M1] == 0 else Cycle.MEMRD
                elif pins[Pin.WR] == 0:
                    cycle = Cycle.MEMWR
            elif pins[Pin.IORQ] == 0: # default to not asserted
                if pins[Pin.M1] == 0:
                    cycle = Cycle.INTACK
                elif pins[Pin.RD] == 0:
                    cycle = Cycle.IORD
                elif pins[Pin.WR] == 0:
                    cycle = Cycle.IOWR
            if pins[Pin.BUSAK] == 0:
                cycle = Cycle.NONE # the bus is another device's

            if cycle != Cycle.NONE:
                self.bus_data = reduce_bus(pins[Pin.D0:Pin.D7+1])
            if cycle != self.prev_cycle:
                if self.prev_cycle == Cycle.NONE:
                    self.on_cycle_begin(reduce_bus(pins[Pin.A0:Pin.A15+1]))
                    self.on_timing_begin(cycle, pins[Pin.MREQ])
                elif cycle == Cycle.NONE:
                    self.on_cycle_end()
                else:
                    self.on_cycle_trans()
            self.prev_cycle = cycle

    def on_cycle_begin(self, bus_addr):
        if self.pend_addr is not None:
            self.put_text(self.addr_start, Ann.ADDR,
                          '{:04X}'.format(self.pend_addr))
        self.addr_start = self.samplenum
        self.pend_addr  = bus_addr

    def on_cycle_end(self):
        self.on_timing_end()
        self.pending.append((self.prev_cycle, self.pend_addr, self.bus_data,
                             self.samplenum))
        if len(self.pending) > LOOKAHEAD:
            self.disassemble_cycle()

        if self.ann_data is not None:
            self.put_text(self.data_start, self.ann_data,
                          '{:02X}'.format(self.pend_data))
        self.data_start = self.samplenum
        self.pend_data  = self.bus_data
        self.ann_data   = ann_data_cycle_map[self.prev_cycle]

    def on_cycle_trans(self):
        self.put_text(self.samplenum - 1, Ann.WARN,
                      'Illegal transition between control states')
        self.pend_addr = None
        self.ann_data  = None
        self.ann_dasm  = None
        self.timing    = None

    def flush(self):
        # The samples have ended: no more machine cycles to wait for.
        while self.pending:
            self.disassemble_cycle()
        if self.rises:
            self.put_timing(self.rises[-1])

    def on_clock(self, pins):
        clk, m1, mreq = pins[Pin.CLK], pins[Pin.M1], pins[Pin.MREQ]
        if self.prev_clk == 0 and clk == 1:
            self.rises.append(self.samplenum)
        if self.rises:
            if self.prev_m1 == 1 and m1 == 0:
                self.m1_rise = self.rises[-1]
            if self.prev_mreq == 1 and mreq == 0:
                self.mreq_rise = self.rises[-1]
            if pins[Pin.BUSAK] == 0:
                self.granted.add(self.rises[-1])
        self.prev_clk, self.prev_m1, self.prev_mreq = clk, m1, mreq

    def on_timing_begin(self, cycle, mreq):
        # Find the rising clock edge that began T1. /M1 falls just after it,
        # and /MREQ (and a memory read's /RD) in T1's second half. /IORQ falls
        # just after T2's rising edge, and a memory write's /WR in T2's second
        # half.
        if cycle in (Cycle.FETCH, Cycle.INTACK):
            t1 = self.m1_rise
        elif cycle == Cycle.MEMWR and mreq == 0:
            t1 = self.mreq_rise
        else:
            back = 1 if cycle == Cycle.MEMRD else 2
            t1 = self.rises[-back] if len(self.rises) >= back else None
        if t1 not in self.rises:
            self.timing = None
            return
        self.put_timing(t1)
        self.timing  = (cycle, t1, None)
        self.rises   = self.rises[self.rises.index(t1):]
        self.granted = {t for t in self.granted if t >= t1}

    def on_timing_end(self):
        # Every machine cycle's strobes end in T3: at its rising edge if it is
        # an opcode fetch or an interrupt acknowledge, else at its falling one.
        if self.timing is not None:
            self.timing = (self.timing[0], self.timing[1], self.rises[-1])

    def put_timing(self, end):
        # Print the last machine cycle's T-states, the next one's T1 (or the
        # last clock seen) beginning at sample end.
        if self.timing is None or self.timing[2] is None:
            return
        (cycle, t1, t3) = self.timing
        self.timing = None
        clocks = [t for t in self.rises if t1 <= t < end]
        if t3 not in clocks:
            return
        (name, short, auto) = mcycle_info[cycle]
        waits = clocks.index(t3) - 2 - auto
        if waits < 0: # not a Z80's clock, or sampled too slowly
            return
        # The CPU's own clocks: it may grant the bus after this machine cycle,
        # or before internal ones that no strobe shows, which are counted here.
        own = [t for t in clocks if t not in self.granted]
        labels = [(Ann.TSTATE, 'T1'), (Ann.TSTATE, 'T2')]
        labels += [(Ann.TWAIT, 'TW*')] * auto + [(Ann.TWAIT, 'TW')] * waits
        labels += [(Ann.TSTATE, 'T%d' % (i + 3))
                   for i in range(len(own) - len(labels))]
        labels = dict(zip(own, labels))
        ends = dict(zip(clocks, clocks[1:] + [end]))
        for t in clocks:
            (ann, label) = labels.get(t, (Ann.TBUS, 'TX'))
            self.put(t, ends[t], self.out_ann, [ann, [label]])
        length = '%dT' % (len(own) - waits)
        plus = ''
        if waits:
            plus = ' + %d wait%s' % (waits, 's' if waits > 1 else '')
        self.put(t1, ends[own[-1]], self.out_ann, [Ann.MCYCLE, [
            name + ': ' + length + plus, short + ' ' + length + plus,
            length + ('+%d' % waits if waits else '')]])

    def disassemble_cycle(self):
        (self.cycle, self.cycle_addr, self.cycle_data,
            self.cycle_end) = self.pending.pop(0)
        self.instr_len += 1
        self.op_state = self.op_state()
        if self.ann_dasm is not None:
            self.put_disasm()
        if self.op_state == self.state_RESTART:
            self.op_state = self.state_IDLE()
        self.last_data = self.cycle_data

    def put_disasm(self):
        text = formatter.format(self.mnemonic, r=self.arg_reg, d=self.arg_dis,
                                j=self.arg_dis+self.instr_len, i=self.arg_imm,
                                ro=self.arg_read, wo=self.arg_write)
        if self.ann_dasm == Ann.INSTR and self.int_prefix:
            text = self.int_prefix + text
            self.ann_dasm   = Ann.INT
            self.int_prefix = ''
        self.put(self.dasm_start, self.cycle_end, self.out_ann,
                 [self.ann_dasm, [text]])
        self.ann_dasm   = None
        self.dasm_start = self.cycle_end

    def put_text(self, ss, ann_idx, ann_text):
        self.put(ss, self.samplenum, self.out_ann, [ann_idx, [ann_text]])

    def state_RESTART(self):
        return self.state_IDLE

    def next_cycles(self, count):
        return [c[0] for c in self.pending[:count]]

    def is_nmi(self):
        # The Z80 fetches an opcode as usual when it accepts an NMI, but
        # ignores it: it pushes that opcode's address, and goes to 0066h.
        if self.cycle != Cycle.FETCH or self.next_cycles(3) != \
                [Cycle.MEMWR, Cycle.MEMWR, Cycle.FETCH]:
            return False
        if self.cycle_addr is None:
            return self.halted or self.cycle_data not in push_opcodes
        (hi, lo, handler) = self.pending[:3]
        return handler[1] == NMI_HANDLER and \
            (hi[2] << 8) | lo[2] == self.cycle_addr

    def interrupt_text(self):
        # What the interrupt just acknowledged does, or None if it executes
        # the instruction on the data bus (IM 0).
        if self.next_cycles(3) == [Cycle.MEMWR, Cycle.MEMWR, Cycle.MEMRD]:
            text = 'INT (IM 2)'
            vector = self.pending[2:4]
            if vector[0][1] is not None:
                text += formatter.format(', vector at {:04H}h', vector[0][1])
            if len(vector) == 2 and vector[1][0] == Cycle.MEMRD:
                text += formatter.format(', to {:04H}h',
                                         (vector[1][2] << 8) | vector[0][2])
            return text
        if self.next_cycles(3) == [Cycle.MEMWR, Cycle.MEMWR, Cycle.FETCH] \
                and self.int_mode in (None, 1) \
                and self.pending[2][1] in (None, IM1_HANDLER):
            if self.int_mode == 1:
                return 'INT (IM 1), to 0038h'
            return 'INT' if self.pending[2][1] is None else 'INT, to 0038h'
        return None

    def state_IDLE(self):
        if self.cycle not in (Cycle.FETCH, Cycle.INTACK):
            self.halted = False
            return self.state_IDLE
        self.want_dis   = 0
        self.want_imm   = 0
        self.want_read  = 0
        self.want_write = 0
        self.want_wr_be = False
        self.op_repeat  = False
        self.arg_dis    = 0
        self.arg_imm    = 0
        self.arg_read   = 0
        self.arg_write  = 0
        self.arg_reg    = ''
        self.mnemonic   = ''
        self.instr_pend = False
        self.read_pend  = False
        self.write_pend = False
        self.dasm_start = self.cycle_end
        self.op_prefix  = 0
        self.instr_len  = 0
        self.int_prefix = ''
        text = None
        if self.is_nmi():
            text = 'NMI, to 0066h'
        elif self.cycle == Cycle.INTACK:
            text = self.interrupt_text()
            if text is None:
                self.int_prefix = 'INT (IM 0): '
        elif self.halted and self.halt_addr in (None, self.cycle_addr):
            # A halted CPU fetches the opcode after HALT over and over, and
            # ignores it. (An address other than that comes from a reset.)
            self.halt_addr = self.cycle_addr
            self.mnemonic  = 'Halted'
            return self.state_HALTED
        self.halted = False
        if text is not None:
            self.mnemonic   = text
            self.want_write = 2
            self.want_wr_be = True
            return self.state_INTERRUPT
        if self.cycle_data in (0xCB, 0xED, 0xDD, 0xFD):
            return self.state_PRE1
        else:
            return self.state_OPCODE

    def state_HALTED(self):
        self.ann_dasm = Ann.HALTED
        return self.state_RESTART

    def state_INTERRUPT(self):
        self.ann_dasm = Ann.INT
        return self.state_WOP1

    def state_PRE1(self):
        # In IM 0, a prefix's opcode comes by another acknowledge cycle.
        if self.cycle not in (Cycle.FETCH, Cycle.INTACK):
            self.mnemonic = 'Prefix not followed by fetch'
            self.ann_dasm = Ann.WARN
            return self.state_RESTART
        self.op_prefix = self.last_data
        if self.op_prefix in (0xDD, 0xFD):
            if self.cycle_data == 0xCB:
                return self.state_PRE2
            if self.cycle_data in (0xDD, 0xED, 0xFD):
                return self.state_PRE1
        return self.state_OPCODE

    def state_PRE2(self):
        if self.cycle != Cycle.MEMRD:
            self.mnemonic = 'Missing displacement'
            self.ann_dasm = Ann.WARN
            return self.state_RESTART
        self.op_prefix = (self.op_prefix << 8) | self.last_data
        return self.state_PREDIS

    def state_PREDIS(self):
        if self.cycle != Cycle.MEMRD:
            self.mnemonic = 'Missing opcode'
            self.ann_dasm = Ann.WARN
            return self.state_RESTART
        self.arg_dis = signed_byte(self.last_data)
        return self.state_OPCODE

    def state_OPCODE(self):
        (table, self.arg_reg) = instr_table_by_prefix[self.op_prefix]
        instruction = table.get(self.last_data, None)
        if instruction is None and self.op_prefix in (0xDD, 0xFD):
            # An instruction without HL, H or L: the prefix has no effect.
            instruction = main_instructions.get(self.last_data, None)
        elif instruction is None and self.op_prefix == 0xED:
            instruction = (0, 0, 0, 0, False,
                           'NOP (ED {:02X}h)'.format(self.last_data))
        self.op_prefix = 0
        if instruction is None:
            self.mnemonic = 'Invalid instruction'
            self.ann_dasm = Ann.WARN
            return self.state_RESTART
        (self.want_dis, self.want_imm, self.want_read, want_write,
                self.op_repeat, self.mnemonic) = instruction
        if self.mnemonic == 'HALT':
            self.halted    = True
            self.halt_addr = None
        elif self.mnemonic.startswith('IM '):
            self.int_mode = int(self.mnemonic[3])
        self.want_write = abs(want_write)
        self.want_wr_be = (want_write < 0)
        if self.want_dis > 0:
            return self.state_POSTDIS
        if self.want_imm > 0:
            return self.state_IMM1
        self.ann_dasm = Ann.INSTR
        if self.want_read > 0 and self.cycle in (Cycle.MEMRD, Cycle.IORD):
            return self.state_ROP1
        if self.want_write > 0 and self.cycle in (Cycle.MEMWR, Cycle.IOWR):
            return self.state_WOP1
        return self.state_RESTART

    def state_POSTDIS(self):
        self.arg_dis = signed_byte(self.last_data)
        if self.want_imm > 0:
            return self.state_IMM1
        self.ann_dasm = Ann.INSTR
        if self.want_read > 0 and self.cycle in (Cycle.MEMRD, Cycle.IORD):
            return self.state_ROP1
        if self.want_write > 0 and self.cycle in (Cycle.MEMWR, Cycle.IOWR):
            return self.state_WOP1
        return self.state_RESTART

    def state_IMM1(self):
        self.arg_imm = self.last_data
        if self.want_imm > 1:
            return self.state_IMM2
        self.ann_dasm = Ann.INSTR
        if self.want_read > 0 and self.cycle in (Cycle.MEMRD, Cycle.IORD):
            return self.state_ROP1
        if self.want_write > 0 and self.cycle in (Cycle.MEMWR, Cycle.IOWR):
            return self.state_WOP1
        return self.state_RESTART

    def state_IMM2(self):
        self.arg_imm |= self.last_data << 8
        self.ann_dasm = Ann.INSTR
        if self.want_read > 0 and self.cycle in (Cycle.MEMRD, Cycle.IORD):
            return self.state_ROP1
        if self.want_write > 0 and self.cycle in (Cycle.MEMWR, Cycle.IOWR):
            return self.state_WOP1
        return self.state_RESTART

    def state_ROP1(self):
        self.arg_read = self.last_data
        if self.want_read < 2:
            self.mnemonic = '{ro:02X}'
            self.ann_dasm = Ann.ROP
        if self.want_read > 1:
            return self.state_ROP2
        if self.want_write > 0:
            return self.state_WOP1
        if self.op_repeat and self.cycle in (Cycle.MEMRD, Cycle.IORD):
            return self.state_ROP1
        return self.state_RESTART

    def state_ROP2(self):
        self.arg_read |= self.last_data << 8
        self.mnemonic = '{ro:04X}'
        self.ann_dasm = Ann.ROP
        if self.want_write > 0 and self.cycle in (Cycle.MEMWR, Cycle.IOWR):
            return self.state_WOP1
        return self.state_RESTART

    def state_WOP1(self):
        self.arg_write = self.last_data
        if self.want_write > 1:
            return self.state_WOP2
        self.mnemonic = '{wo:02X}'
        self.ann_dasm = Ann.WOP
        if self.want_read > 0 and self.op_repeat and \
                self.cycle in (Cycle.MEMRD, Cycle.IORD):
            return self.state_ROP1
        return self.state_RESTART

    def state_WOP2(self):
        if self.want_wr_be:
            self.arg_write = (self.arg_write << 8) | self.last_data
        else:
            self.arg_write |= self.last_data << 8
        self.mnemonic = '{wo:04X}'
        self.ann_dasm = Ann.WOP
        return self.state_RESTART
