# MT Modem

## Purpose

MT Modem is a terminal emulation program that will support Ymodem transfers (future). The emulated terminal is the Heathkit H-19 which is the same terminal used with the Heathkit H-89 for the early 1980's. MT stands for Micronics Technology, the company I created in 1984 to support the Heathkit community of computers. 

## Releases
The Windows PC release does not include the CP/M and HDOS versions. I will rectify that shortly.

### What Windows MT Modem does
MT Modem (MT_MDM.exe) turns a Windows PC into a Heathkit H19 terminal. It connects to a computer such as an H89 through a COM port and behaves like the real H19:

- Draws the screen with the Heathkit19 TrueType font, or with the original H19 character ROM if you prefer.
- Understands the H19 escape codes, including the 25th line, reverse video, graphics characters, insert/delete character and line, and the keypad modes. A subset of ANSI mode is supported too.
- Maps the PC keyboard to the H19 keyboard: arrow keys, Insert, Delete, Home, End, Page Up and Page Down, and the H19 top row of keys on the function keys.
- Keeps a scrollback history (10,000 lines by default) you can scroll through, select from and copy.
- Copies the last 200 lines shown on the terminal with one keystroke.
- Sends and receives files with XMODEM, XMODEM-1K, YMODEM (batch) and ZMODEM.

## Status
18 Dec 2026 - Used Claude to code bit mapped terminal window and complete H19 emulation

26 Jan 2023 - RichTextBox solution using TrueType Font developed from H-19 Font ROM. Basic Terminal capability (Serial connection, basic screen handling)

16 Jan 2023 - Initial version that supports bare bones terminal communication via serial port. Terminal is bitmapped using original Heathkit H-19 Font ROM

