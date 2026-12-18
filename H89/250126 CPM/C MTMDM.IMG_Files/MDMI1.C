/* MDMI1.C
   MT Modem include file routines */
/* uses port in Setup() and DTR and CTS functions */

#include "printf.h"
#include "mdm.h"

/* These globals are used in other modules   */
/* Modify .MAC file to add names so the EXTRN command can find them */

extern unsigned *ticks;
extern char statline[] ;
extern int baudrate ;           /* global baud rate divisor */
extern int baud;                       /* global baud speed */
extern char port;                /* Serial port */
extern char dtrFlag, rtsFlag;    /* DTR & RTS on flag */
extern char rtsVal ;             /* current value for RTS */
extern char fastFlag;
int tranSize = 1024;            /* Default packet size */
char xyModem = 'X';             /* Default Xmodem */
int  rdata ;                    /* used in rcvchar() assembly */
/* interrupt handling variables */
extern int isrFlag;           /* Command line flag for ISR */
char dbuf[DBUFSZ ], *dhead, *dtail ;
int dcnt;           /* dhead used in isr()`; dcnt, dtail used in rcvchar() */
char ibuf[3], *ivec;
int isrActive = 0;

extern int isr(); /* required declration for isr */
/* end ISR var */

#ifdef SMALLZ
char Curstr[] = { ESC, '[', ' ',';', ' ','f', 0 } ;         /* cursor string */
char ClrEOL[] = { ESC, '[','0','K', 0 } ;                /* Clear to End of Line */
char ClrScr[] = { ESC, '[', '2', 'J', 0 }  ;               /* Clear the screen */
char SaveCur[] = { ESC, '7', 0 }  ;       /* Save the current cursor position */
char RetCur[] = { ESC, '8', 0 }    ;      /* Restore to previous saved pos. */
char On25[] =   { ESC, 'x', '1', 0 } ;           /* Enable 25th line  */
char Off25[] =  { ESC, 'y', '1', 0 }  ;          /* Disable 25th line  */
#else

char Curstr[] = { ESC, 'Y', ' ', ' ', 0 } ;         /* cursor string */
char ClrEOL[] = { ESC, '[','K', 0 } ;                /* Clear to End of Line */
char ClrScr[] = { ESC, '[','E', 0 }  ;               /* Clear the screen */
char SaveCur[] = { ESC, 'j', 0 }  ;       /* Save the current cursor position */
char RetCur[] = { ESC, 'k', 0 }    ;      /* Restore to previous saved pos. */
char On25[] =   { ESC, 'x', '1', 0 } ;           /* Enable 25th line  */
char Off25[] =  { ESC, 'y', '1', 0 }  ;          /* Disable 25th line  */
#endif

/*********** DEBUG ROUTINES ***********/
/***** Trip ****/
/* jumps to int 5 location */
trip()
{
#asm
.z80
    rst    28h
.8080
#endasm
}

/****** Dump *****/
dump()
{
int i, j;
for(i = 0; i < 8; i++)
    {
    printf("%2x: ", i * 8);
    for(j = 0; j < 8; j++)
        printf("%2x ", peek(i*8+j));
    printf("\n");
    }
puts("\n");
}


/********** End DEBUG *********/

/*************** SetBaud *********************/
SetBaud()
    {
    int i ;
    char *ptr, *ptrb ;

    ptr = "\0";
    ptrb = "";
    puts( SaveCur ) ;             /* save the cursor position */
    puts( On25 ) ;                /* enable the 25th line */
    gotoXY( 1,25 ) ;        /* go to line 25 */

    printf("%s%s%cK", "Baud? 1) 19200 2) 9600 3) 4800 4) 1200 ",
                      "  Port? 5) D0 6) D8 7) E0", ESC );
    do i = GetCon() ;
        while (i == 0) ;
    puts( Off25 );
    puts( RetCur );
    CleanISR();             /* disable old UART before changing port */
    switch (i-'0') {
        case 1: baudrate = B19200 ;
                ptr = "19200" ;
                baud = 19200;
                break ;
        case 2: baudrate = B9600 ;
                ptr = "9600" ;
                baud = 9600;
                break ;
        case 3: baudrate = B4800 ;
                ptr = "4800" ;
                baud = 4800;
                break ;
        case 4: baudrate = 0x60 ;
                ptr = "1200" ;
                baud = 1200;
                break ;
        case 5: port = 0xd0  ;
                ptrb = "D0" ;
                break ;
        case 6: port = 0xd8;
                ptrb = "D8" ;
                break ;
        case 7: port = 0xe0;
                ptrb = "E0";
                break ;
        }
    if(*ptr != 0)
        {
        strcpy( statline, ptr );
        for( i = strlen(ptr); i < 14; i++)
            statline[i] = ' ';
        statline[ 13 ] = '8' ;
        statline[ 14 ] = 'N' ;
        statline[ 15 ] = '1' ;
        statline[ 16 ] = ' ' ;

        }
    if(*ptrb != 0)
        {
        statline[16] = ' ';
        statline[17] = *ptrb++;
        statline[18] = *ptrb;
        statline[19] = 0;
        printf("\nBase Serial Port = %2x\n",port);
        SetPort();
        }
/*printf("%d %s Port %s\n",strlen(statline),statline, ptrb);
*/
    SetPort();
    if(isrFlag) SetISR();
    Setup(baudrate);
    Stat25() ;               /* write the status on the 25th line */
    return 0 ;
    }
/********************* SetPort *********************/
/* modifies code to update MODDATP value
   osport - Ostatus = port + 5
   isport - Istatus = port + 5
   sdport - Send    = port
   rcport - rcvchar = port
   rrts   - ResetRTS = port + 4
   srts   - SetRTS   = port + 4
   rdtr   - ResetDTR = port + 4
   sdtr   - SetRTS   = port + 4
   ctsport- CTSstatus= port + 4
   N/A uses ld hl, port -- isrport - isr     = port
*/

SetPort()
  {
#asm
  .z80
  ld       a,(port)
  ld       (sdport+1), a
  ld       (rcport+1), a
;  ld       (isrport+1), a
  add      a,4
  ld       (mdmctlport+1), a

  inc      a       ; +5
  ld       (osport+1), a
  ld       (isport+1), a

  inc      a       ; +6
  ld       (ctsport+1),a
  .8080
#endasm
  }


/********************* SetYmodem *********************/
setYmodem()
    {
    char ch ;

    do
        {
        printf("Options? 1) Transfer Block 128 bytes\n");
        printf("         2) Transfer Block 1024 bytes\n");
        printf("         3) Xmodem\n");
        printf("         4) Ymodem\n");
        printf("         0) Exit\n",);
        printf("    ?: ");

        do ch = GetCon() ;
           while (ch == 0) ;
        printf("%c\n", ch);
        switch (ch)
           {
           case '1':
                    tranSize = 128;
                    printf("Block size: %d\n",tranSize);
                    break ;
           case '2':
                    tranSize = 1024;
                    printf("Block size: %d\n",tranSize);
                    break ;
           case '3':
                    xyModem = 'X';
                    printf("Set for Xmodem\n");
                    break ;
           case '4':
                    xyModem = 'Y';
                    printf("Set for Ymodem\n");
                    break ;
           }
        } while(ch != '0')   ;

    }
/********************** FlushCon ******************
/* flush console
/* intput: none
/* output: void
*/
FlushCon()
    {
    int ch ;

    while((ch=GetCon())!= 0);
    }

/********************* Modem Control ***************************/
/* Sets DTR and RTS base on dtrVal and rtsVal    */

MdmCtl()
  {
#asm
    .Z80

     ld   a,(dtrFlag)
     ld   b,a
     ld   a,(rtsVal)
     or   b
mdmctlport:
     out (MODDATP+4),a
     .8080
#endasm
  }

/*********************  Output Status ***************************/
/* Test UART ready for char. Port +5, bit 5 */
Ostatus()
  {
#asm
    .Z80
osport:     in    a, (MODDATP+5)
     and   20h
     ld    l,a
     ld    h,0
    .8080
#endasm
  }
/*********************  Input Status ***************************/
/* Test Data ready. Port + 5, bit 0 = data ready, bit 1 = overrun */

Istatus()
  {
  if(isrFlag) return dcnt != 0;
#asm
    .Z80
isport:
    in     a,(MODDATP+5)
    and    3
    ld     l,a
    ld     h,0
    .8080
#endasm
  }


/*********************  CTS Status ***************************/
/* Return CTS status. 1 for CTS low, 0 for CTS high
 */

CTSstatus()
  {
#asm
    .Z80
ctsport:     in    a, (MODDATP+6)
     and   10h
     ld    l,a
     ld    h,0
    .8080
#endasm
  }
/*********************  Slow  ***************************/

Slow()
  {
#asm
    .Z80
    ld   a,(CTLPRT)
    and  NSPDBIT
    ld   (CTLPRT), a
    OUT  (H88CTL), A
    .8080
#endasm
  fastFlag = 0;
  }
/*********************  Fast ***************************/

Fast()
  {
#asm
    .Z80
    ld   a,(CTLPRT)
    OR   SPDBIT
    ld   (CTLPRT), a
    OUT  (H88CTL), A
    .8080
#endasm
  fastFlag = 1;
  }

/*********************  Send ***************************/

Send( ch )
    char  ch;
    {
    while ( !Ostatus() );   /* wait until ready */
#asm
    .Z80
     ld   hl,2
     add  hl,sp
     ld   a,(hl)
sdport:
     out   (MODDATP),a
     .8080
#endasm
    }

/*********************  rcvchar ***************************/
/* uses global var rdata for assembly language access */

rcvchar()
   {
   rdata = -1 ;   /* set error condition, use global for assembly access */
   if( isrFlag == 0)
       {
       if ((Istatus() & 1) == 1)
           {
#asm
.z80
rcport:
    in    a, (MODDATP)
    ld    l,a
    ld    h,0
    ld    (rdata),hl
.8080
#endasm
           }
       }
     else
       {
       di();
       if(dcnt != 0)
           {
           rdata = *dtail++ & 0xff;
           dtail = (dtail < dbuf+DBUFSZ)? dtail:dbuf;
           --dcnt;
           }
       ei();
       }
   return rdata ;
   }
/*********  DataBuff *******/
DataBuff()
{
    puts( SaveCur ) ;             /* save the cursor position */
    gotoXY( 40,1 ) ;        /* go to line 25 */
    printf("HTD %d %d %d", dhead-dbuf, dtail-dbuf, dcnt);
    puts(RetCur) ;
}


/******* ovrrun *********/
/* test for over run condition */

ovrrun()
    {
#asm
    .z80
    ld   a,(port)
    ld   c,5
    add  a,c
    ld   c,a
    in    a,(c)    ;a,(MODDATP+5)
    and   2
    ld    h,0
    ld    l,a
    .8080
#endasm
    }



/*********************  Readline ***************************/

Readline( cnt )
  unsigned cnt;
  {
  int m, st ;

  cnt = cnt * TICKSEC  ;  /* H89 = 500 number of 2ms in a second plus current offset*/
                             /* Small Z80 tick = 65.2 ms, 16 /sec */
  *ticks = 0;
  m  = -1;                   /* error value */
  while( cnt > *ticks )
      {
      m = rcvchar() ;
      if (m != -1 )    /* break if data received  */
          break;
      }
  return m  ;
  }


/*********************  GetCon ***************************/

GetCon()
    {
/*  HDOS */
#ifdef HDOS
#asm
        scall   1       ; check console stat, return 0 if not ready
        lxi     h,0
        rc
        mov     l,a     ; Had a char, so return it in HL
#endasm
#else
/* CP/M    */
#asm
        .z80
;        jp      getc0
        ld      e, 0ffh
        ld      c, 6
        call    5
        ld      hl,0
        ld      l,a
        jp      getc2
getc0:  ld      hl, 0           ; return 0 if no char
getc1:  in      a,(CONPORT+5)   ; check console status
        and     1
        jr      z,getc2         ; no data, return
        in      a, (CONPORT)
        ld      l,a
getc2:
        .8080
#endasm
#endif
    }

/*********************  SendText ***************************/
SendText( str )
  char *str;
  {
  while ( *str != 0 )
      Send( str++ );
  }


/******************* Setup ********************/
/* Setup UART */

Setup( baud )
int baud;
{
#asm
        .z80
        di
        ld      hl,2
        add     hl,sp             ; C80 baud argument
        ld      a,(port)
        ld      b,a
        add     a,3
        ld      c,a
        ld      a,3
        out     (c),a             ; clear DLAB before touching IER
        ld      c,b
        inc     c
        xor     a
        out     (c),a             ; disable UART interrupts during setup
        inc     c
        inc     c
        ld      a,83h
        out     (c),a             ; enable divisor latch
        ld      c,b
        ld      a,(hl)
        out     (c),a
        inc     hl
        inc     c
        ld      a,(hl)
        out     (c),a
        inc     c
        inc     c
        ld      a,3
        out     (c),a             ; 8N1, DLAB off
        inc     c
        ld      a,(dtrFlag)
        ld      d,a
        ld      a,(rtsVal)
        or      d
        out     (c),a             ; modem control
        ld      c,b
        inc     c
        ld      a,(isrFlag)
        and     1
        out     (c),a             ; enable RX only, vector already installed
        ei
        ld      hl,0
        ret
        .8080
#endasm
}

/****** Interrupt routines *****/

di()
{
#asm
    di
#endasm
}

ei()
{
#asm
     ei
#endasm
}

/************** setISR ************/

SetISR()
    {
    int j, isrval;
    if(isrActive) return;
    di();
    ivec = 5 * 8;
    for(j = 0; j < 3; j++)
        ibuf[j] = *(ivec+j);
    dtail = dhead = dbuf;
    dcnt = 0;
    isrval = isr;
    *ivec = 0xc3;
    *(ivec+1) = isrval & 0xff;
    *(ivec+2) = isrval >> 8;
    isrActive = 1;
    ei();
    }

CleanISR()
    {
    int j;
    if(isrActive == 0) return;
    di();
#asm
    .z80
    ld      a,(port)
    inc     a
    ld      c,a
    xor     a
    out     (c),a
    .8080
#endasm
    for(j = 0; j < 3; j++)
        *(ivec+j) = ibuf[j];
    isrActive = 0;
    ei();
    }

FlushRx()
    {
    di();
    dtail = dhead = dbuf;
    dcnt = 0;
    ei();
    }

/* RX-only handler. Drain the UART even when the ring is full, dropping
   new bytes rather than overwriting unread data. No C runtime calls. */
isr()
    {
#asm
    .z80
    push    af
    push    hl
    push    bc
    push    de
    ld      a,(port)
    ld      b,a
isrport:
    ld      a,b
    add     a,5
    ld      c,a
    in      a,(c)
    and     1
    jp      z,isrexit
    ld      c,b
    in      a,(c)
    push    af
    ld      hl,(dcnt)
    ld      de,DBUFSZ
    or      a
    sbc     hl,de
    jp      c,isrstore
    pop     af
    jp      isrport
isrstore:
    pop     af
    ld      hl,(dhead)
    ld      (hl),a
    inc     hl
    ld      (dhead),hl
    ld      de,dbuf+DBUFSZ
    or      a
    sbc     hl,de
    jp      nz,isr001
    ld      hl,dbuf
    ld      (dhead),hl
isr001:
    ld      hl,(dcnt)
    inc     hl
    ld      (dcnt),hl
    jp      isrport
isrexit:
    pop     de
    pop     bc
    pop     hl
    pop     af
    ei
    reti
    .8080
#endasm
    }

/*************** putcon *****************************/
/* Put char c out port e8h  */

putcon( c )
  char c ;
  {
#asm
        .z80
        ld      hl,4            ; get the pointer to the string
        call    mtoffset
putc1:  in      a,(CONPORT+5)   ; check console status
        and     20h
        jr      z,putc1         ; loop until console ready
        ld      a,(hl)
        out     (CONPORT),a
putce:  ld      hl,0            ; return success
        ret
        .8080
#endasm
  }

/*************** puts *****************************/
/* Put a string S to port e8h until 0 */

puts( s )
  char *s ;
  {
/*  printf("%s", s);
/*/
#asm
        .z80
        ld      hl,4            ; get the pointer to the string
        call    mtoffset
puts1:  in      a,(CONPORT+5)   ; check console status
        and     20h
        jr      z,puts1         ; loop until console ready
        ld      a,(hl)
        or      a               ; check for 0
        jr      z,putse         ; done
        out     (CONPORT),a
        inc     hl              ; point to next
        jr      puts1
putse:  ld      hl,0            ; return success
        ret
;
mtoffset::
        add     hl,sp           ; HL contains offset to value in stack
        ld      a,(hl)          ; get LS byte
        inc     hl              ; point to MS byte
        ld      h,(hl)          ; get MS byte
        ld      l,a             ; load LS byte into L
        ret
        .8080
#endasm
  }



/*************** goto XY *****************************/
gotoXY( x,y )
   int x, y;        /* x = col, y = row     */
    {
/*    printf("%c[%d;%df",ESC,x,y);
*/
#asm
        .z80
        ld      hl,6            ; get x
        call    mtoffset
        ld      de,31           ; add video offset
        add     hl,de
        ld      a,l             ; save the x value
        ld      (curstr+3),a
        ld      hl,4            ; get y
        call    mtoffset
        ld      de,31
        add     hl,de           ; add video offset for y
        ld      a,l
        ld      (curstr+2),a
        ld      hl,curstr       ; get address of XY cursor string
        push    hl              ; put on stack for puts()
        call    puts
        pop     bc              ; fix stack
        ld      hl,0            ; return 0
        ret
        .8080
#endasm
}