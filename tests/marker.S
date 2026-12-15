# Disposable FAT16 test guest. BIOS EDD reads only, no disk writes.
.code16
.global _start
_start:
    jmp start
    nop
    .ascii "QEMUM   "
    .word 512
    .byte 4
    .word 1
    .byte 2
    .word 512,32768
    .byte 0xf8
    .word 32,63,16
    .long 0,0
    .byte 0x80,0,0x29
    .long 0x01020304
    .ascii "NO NAME    FAT16   "
start:
    cli
    xorw %ax,%ax
    movw %ax,%ss
    movw $0x7c00,%sp
    movw %ax,%ds
    movw %ax,%es
    cld
    sti
    movb %dl,drive
    call read_marker
    decb remaining
    jz success
    incb drive
    call read_marker
success:
    movb $0x10,%al
    jmp quit
fail:
    movb $0x11,%al
quit:
    movw $0xf4,%dx
    outb %al,%dx
halt:
    hlt
    jmp halt
read_marker:
    movw $65,packet+8
    call read_sector
    movw $0x600,%si
    movw $filename,%di
    movw $11,%cx
    repe cmpsb
    jne fail
    cmpl $32,0x61c
    jne fail
    movw 0x61a,%ax
    subw $2,%ax
    cmpw $8100,%ax
    ja fail
    shlw $2,%ax
    addw $97,%ax
    movw %ax,packet+8
    call read_sector
    movw $0x600,%si
    movw $32,%cx
output:
    lodsb
    outb %al,$0xe9
    loop output
    ret
read_sector:
    movw $1,packet+2
    movw $packet,%si
    movb drive,%dl
    movb $0x42,%ah
    int $0x13
    jc fail
    ret
.balign 4
packet:
    .byte 16,0
    .word 1,0x600,0
    .quad 0
filename: .ascii "CONTROL TXT"
drive: .byte 0
.org 509
remaining: .byte 1
.word 0xaa55
