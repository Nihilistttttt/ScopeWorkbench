# SPD3000X 系列（SPD3303X/3303X-E）可编程直流电源 快速指南（提取自官方 PDF）

- 来源: D:/DownloadData/SPD3303X_QuickStart_E02A.pdf
- 页数: 43
- 适用型号: SPD3303X / SPD3303X-E（SPD3000X 系列，同为 SPD3305X/3306X 参考）
- 用途: 面板操作、LAN 设置与 SCPI 命令权威参考（*IDN?、INST/MEAS/CURR/VOLT/OUTP/TIMEr 子系统，见第 32~37 页），写代码前先查这里，不要凭记忆猜命令。

---

## 第 1 页

SPD3303X/3303X-E

Programmable

DC Power Supply

Quick Start

EN
_02A

---

## 第 2 页


---

## 第 3 页

SPD3000X Quick Start
I

C
opyright and Statement

Copyright

SIGLENT TECHNOLOGIES CO., LTD
. All rights reserved.

Trademark Information

SIGLENT

is registered trademark of
SIGLENT TECHNOLOGIES CO., LTD.

Statement

⚫

SIGLENT

products are protected by patent laws in and outside of the P.R
.

China.

⚫

SIGLENT

reserves the rights to change the specification and price.

⚫

Information in this publication repl
aces all previous corresponding

published material.

⚫

Contents in this manual are not all
owed to be copied, extracted or

translated in any form or by
any means without
SIGLENT
’s permission

---

## 第 4 页

II

SPD3000X Quick Start

General Safety Summary

Please review the following safety precauti
ons carefully to avoid personal

injury or damage to this
product or any prod
uct connected to it. To prevent

potential da
nger, please use the instrument as
specified.

Use proper power cord

Only the power cord designed for the ins
trument and authorized by local

country could be used.

Power supply

AC Input Voltages: 100V/110V/220V/230V ±10%, 50/60Hz.

Use proper fuse

The
fuse types: 100V/110V: T6.3A/250V; 220V/230V: T3.15A/250V;

Make sure to use the correct type of fuse before turning on the instrument.

Do not connect the power cord before replacing the fuse.

Find out the reason why the fuse burned out before replacing the

fuse.

Ground the instrument

The instrument is grounded through the protecti
ve terra conductor of the power

cord. To avoid electric
shock, the grounding

conductor must be connected to

the earth. Make sure that the instrument
is
properly grounded before an
y

inputs or outputs.

Observe all terminal ratings

To avoid fire or electric shock, please observe

all ratings and symbols on the

instrument. Read this
guide carefully to know more details about the rat
ings

before connection.

Keep proper ventilation

Inadequate ventilation may cause an increase o
f temperature, which will lead

to further damage.
Please keep proper ventilation and check the fan and

air-vents regularly when using the instrument.

---

## 第 5 页

SPD3000X Quick Start
III

Operate condition

Location: indoor, no strong light, almos
t no Interfering pollution;

Comparative humidity: <80%

Altitude: <2000m

Temperature: 0

to 40

Do not operate in an explosive atmosphere

To avoid personal injury or damage to instrume
nt, please do not operate in an

explosive atmosphere.

Keep surface of t
he product clean and dry

To avoid dust or moisture in the air i
nfluence the performance of the

instrument , please keep surface
of the product clean and dry.

Safety Terms and Symbols

Terms may appear on the product:

DANGER:

Indicates direct injury or
hazard that may happen.

WARNING:

Indicates potential injury or hazard that may happen.

CAUTION:

Indicates potential damage to the instrument or other property that

may happen.

Symbols may appear on the product:

Hazardous

Voltage

Protective

Earth Ground

Warning

Earth

Ground

Power

Switch

---

## 第 6 页

IV

SPD3000X Quick Start

SPD3303X/3303X-E Brief Introduction

SPD3303X/3303X-E Programmable DC Power

Supply is convenient, flexible

and multi-function. It
has three independent
outputs, two sets of adjustable

voltage value and a fixed set of selectable
volta
ge value of 2.5V, 3.3V, and 5V,

and it also provides output short circuit and
overload protection
at the same

time.

Main featu
res of SPD3303X/3303X-E

⚫

4.3” TFT color LCD display with content of 16M;

⚫

Three independent outputs, two of whic
h are adjustable, and the total

power up to
220
W;

⚫

Four kinds of input voltage values includ
es 100V, 110V, 220V and 230V to

satisfy different
requi
rements;

⚫

Function of storage and call setting parameters;

⚫

Function of timing output ;

⚫

Function of waveform display, Real-tim
e display of voltage or current

waveforms with digital
display of voltage, current and power values

⚫

Start up screen protective proce
dure every fixed interval(30 minutes)

⚫

Perfect PC software to realize the real-time control through USBTMC and

LAN

.

---

## 第 7 页


---

## 第 8 页


---

## 第 9 页

SPD3000X Quick Start
1

Start Guide

In this chapter, we mainly introduce the

panel and display Interface of

SPD3303X/3303X-E, as well
as the new machi
ne inspection and attentions at

first use. Reading this chapter will gi
ve you a quick
understanding on

operation.

Brief introduction:

⚫

General Inspection

⚫

The front panel

⚫

The rear pan
el

⚫

User interface

⚫

The rear panel

⚫

Output check

---

## 第 10 页

2

SPD3000X Quick Start

General Inspection

Please check the instrument according to the following steps.

1.

Inspect the shipping container.

Keep the damaged shipping container or cushion
ing material until the contents

of the
shipment have
been completely checke
d and the instrument has passed

both electrical and mechanical tests.

The consigner or carrier will be responsible for damages to the i
nstrument

resulting from shipment.
SIGLENT

would
not provide free maintenance or

repl
acement.

2.

Inspect the instrument.

If there are instruments found damaged, defecti
ve or failure in electrical and

mechanical tests, please
contact
SIGLENT
.

3.

Check the accessories.

Please check the accessories according to the p
acking list. If the
accessories

are incomplete or
damaged, please contact
SIGLENT.

---

## 第 11 页

SPD3000X Quick Start
3

Safety Considerations

To ensure that the instrument can work normally, please conduct necessary

inspection before using
the SPD3303X/3303X-E

Input Power Requirement

The SPD3303X/3303X-E all
ows a 50Hz/60Hz f
requency, and four levels of AC

power:
100V/120V/220V/230V. You can select wanted power voltage with the

“
DIP Switch” at the rear panel
according to the actual demand.

Warning

To switch to the wanted power voltage, please disconnect the

power

cord first.

Electrical Check

Please use the power cord provided as access
ory and connects the instrument

to AC power. Check
the power as the following steps.

1.

Connect the power supply

Warning

To avoid electric shock, please make sure that
the instrument is

grounded
correctly.

2.

Turn on the power switch

Press the button

POWER

to enter boot inte
rface, and system return to the

default settings after
a while.

---

## 第 12 页

SPD3000X Quick Start
5

Buttons for setting parameters

Press the button to turn on/off the waveform display interface;

Press the button to set series mode of CH1/CH2, and the logo

“

”
displays at the same time;

Press the button to set parallel mode of
CH1/CH2, and the logo

“

”
displays at the same time;

Press the button to enter the LAN setting and storage function interface
;

Press the button to enter timer setting interface
;

Press the button longer to turn on/off the keylock function and
shorter to turn to
system information interface
;

Buttons for controlling the channel

Press the button to turn on/off all the channels;

Press the button to select CH1 as the current channel;

Press the button to select CH2 as the current
channel;

Press the button to turn on/off the output of current

channel;

Press the button to turn on/off the CH3 output

;

---

## 第 13 页

6

SPD3000X Quick Start

Other buttons

Select the digit position by moving the cursor around
;

Right/Left Direction button. Press the button to
move

the cursor around
;

P
ress

the

Right button

longer

to

enter/exit
the

OCP mode.

The output terminal on front panel

The output terminals of CH1, CH2 and CH3 include positive terminal and

negative terminal, and a
common ground for CH1 and CH2
additional. Each

channel has its own logo. The operation details
are introduced in the

follow-up
”control panel operation”.

---

## 第 14 页

SPD3000X Quick Start
7

User interface

Parallel/Series logo: The logo will be displayed when the corresponding
mode is on

Channel logo

Operating mode logo: The corresponding logo will display when working in
CV or CC mode;

LAN logo: It will display when there is a LAN connection

USB logo: It will display when there is a USB connection;

Set value;

Readback value;

Timer lD: Timer state identification;

Channel output on/off logo;

---

## 第 15 页

8

SPD3000X Quick Start

The rear panel

warning message

The DIP switch of the AC power and its identification.

The description of the AC input voltage

AC power socket

The fan air
vents

CE certification mark

USB interface and identification

LAN interface and identification

TÜ
V certification mark

---

## 第 16 页

SPD3000X Quick Start
9

Output check

The output check includes voltage check in condition of all channels with no

load and current check
in
condition of short circuit so as to make sure that the

instrument correctly responds to operation of
the front panel.

1.

Voltage output check

(1)

Within no load, turn on the power, and make sure the setting current values

of all channels are
not zero;

(2)

Turn on
CH1/CH2 and the instrument work in constant voltage mode.

Check whether the voltage
value could be changed from 0V to 32V.

2.

Current output check

(1)

Turn on the power, and make sure the setting current values of all channels

are not zero;

(2)

Use an insulated wire

to connect the positive and negative terminal of

CH1/CH2;

(3)

Turn on CH1/CH2 and the instrument work in constant current mode.

Check whether the current
value could be changed from 0A to 3.2A.

---

## 第 17 页

10

SPD3000X Quick Start

Control panel operation

In this chapter

,

the function and opera
tion of SPD3303X/3303X-E control panel

will be introduced in
detail to give you an all-around understanding of it, which

will eventually lead to easier work. Brief
introduction:

⚫

Output summary

⚫

CH1/CH2 independent output

⚫

CH3 independent output

⚫

Series output

⚫

Parallel output

⚫

LAN setting

⚫

Save and recall

⚫

Timer

⚫

Waveform display

⚫

Version information

⚫

Upgrade firmware

⚫

Keylock

---

## 第 18 页

SPD3000X Quick Start
11

Output summary

SPD3303X/3303X-E have three independent outputs, two of which are

adjustable in voltage value
and the other one
includes selectable 2.5V, 3.3V or

5.0V

Independent

/

Parallel

/

Series

SPD3303X/3303X-E have three output modes: independent
,

parallel and

series, which can be
selected through the track switch on the front panel. In

the independent mode, the output
current and
voltage are controlled

respectively. In the parallel mode, the current value is twice that of the single

channel. In the series mode, the voltage value is twice that of the single

channel.

Constant voltage

/

current

In the constant current mod
e (independent or tracking mode), the current value

is rated and controlled
through the front panel. The indicator light displays red

and the voltage value is under rating. It will
return to constant voltage mode

when the current value is under dating.

In

the constant voltage mode, the current value is less than the setting value,

and the voltage value
is controlled through the front panel. The indicator light

displays yellow and the current value is
maintained at the set value. It will

return to constant
current mode when the voltage value is under
dating.

---

## 第 19 页

12

SPD3000X Quick Start

CH1/CH2 Independent Output

Instruction

CH1 and CH2 are working in the independent mode, at the same time
,

they

are insulated from the
ground.

Output rating

0~32V/0~3.2A

Operation steps

1.

Make sure that parallel/series mode is off.

2.

Connect load to
the positive and negative terminals of CH1/CH2.

3.

Set voltage and current value of CH1/CH2:

a)

Press “1”/

“
2” button to select the wanted channel

b)

Move the cursor through direction button to select the wanted

parameter(voltage, current),

c)

Press “Fine” to select t
he digit position and then revolve the

mu
lti-function knob to change
the
corresponding parameter.

4.

turn on the output
:

Press “on/off” button to turn on the output, the corresponding indicator light

gets lighted
immediately and “CC” or “CV” is showed on the
current

interface.

Set the OCP mode

P
ress

the

Right button

longer

to

enter/exit
the

OCP mode. In

the

OCP mode, you can set the
overcurrent protection value. If the output current reaches the overcurrent protection value, the
channel output
will be

closed
.

en-USen-USen-USen-US

---

## 第 20 页

SPD3000X Quick Start
13

CH3 Independent mode

Instruction

CH3 is independent from CH1 and CH2, and it works neither in para
llel mode

nor in series mode. Its
voltage and current ratings are respectively 2.5V, 3.3V,

5V and 3.2A.

Output ratings

2.5V/3.3V/5V, 3.2A

Operation steps:

1.

Connect the load to the positive and negative termin
als of CH3 on the front

panel.

2.

Select the wanted voltage value by moving CH3 “DIP switch”.

3.

Turn on the output:

Press “on/off” button to turn on the output, the corresponding indicator light

gets lighted
immediately.

When the current value is higher
than 3.2A, the overload indicator light turns

red and the working
mode turns to CC from CV

Note:

“overload” does not mean abnormal operation.

en-USen-US

---

## 第 21 页

14

SPD3000X Quick Start

CH1/CH2 Series mode

Instruction

In the series mode, CH1 and CH2 are linked internally into one channel which

is

controlled by CH1,
and the output voltage value is twice compared with that

of single channel.

Output rating

0~6
0
V/0~3
.2A

Operation steps

1.

Press the “Ser” button to start the Series mode, the indicator light turns

bright immediately and
the logo “

” displays at the top of screen.

2.

Connect the load to the positive terminal of CH2 and the negative terminal

of CH1;

3.

Set
voltage and current value:

a)

Press “1” button to select the channel 1

b)

Move the cursor through direction button to select the wanted

parameter(voltage, current),

c)

Press “Fine” to select the digit position and then revolve the

multi-function knob to change
the
corresponding parameter.

4.

Press “on/off” button corresponding CH1 to turn on the output

Note:

You can identify the current working state “CC” or ”CV” by referring to

indicator light of
CH1/CH2.(red means CV, yellow means CC)
.

en-USen-US

---

## 第 22 页

SPD3000X Quick Start
15

CH1/CH2 Parallel mode

Instruction

In the parallel mode, CH1 and CH2 are linked internally into one channel which

is controlled by CH1.
Its output current value is twice as much as the single

channel.

Output rating

0~32V/0~6.4A

Operation steps:

1.

Press the “Para” button to start Parallel mode, the indicator light turns

bright immediately and the
logo “

”

display at the top of screen.

2.

Connect the load to the positive and negative terminal of CH1
;

3.

Set voltage and current value:

a)

Press “1” button to select the channel 1

b)

Move the cursor through direction button to select the wanted parameter(voltage, current),

c)

Press “Fine” to select the dig
it position and then revolve the multi-function knob to change
the corresponding parameter.

4.

Press “on/off” button corresponding CH1 to turn on the output

Note:

You can identify the current working state “CC” or “CV” by referring to

indicator light of
CH1/
CH2.(red means CV, green means CC)
;

In parallel mode
,

CH2 only works in CC mode.

en-USen-US

---

## 第 23 页

16

SPD3000X Quick Start

LAN setting

Operation steps

1.

Connect the oscilloscope to your local area network using the network

cable.

2.

Press the “IP/Store” button to enter LAN setting interface.

3.

Press t
he direction button to go to the DHCP line, then revolve the

multi-function knob to turn
ON/OFF the DHCP, then press the multi-function

knob to make the setting effective

⚫

ON:

the DHCP server in the current network will assign the network parameters (such a
s
the IP address) for the instrument.

⚫

OFF:

you can set the IP address, subnet mask, and gateway manually.

➢

Revolve the multi-function knob to change the digit

➢

Press “Fine” to select the digit position

➢

Press the direction button to move the cursor
around

➢

Press the multi-function knob to store the setting.(The setting is

effective only when the
knob is pressed)

4.

The left side of the interface will display the current network settings when setup is completed.

5.

Press “IP/Store” again to exit current inte
rface and return to main interface.

---

## 第 24 页

SPD3000X Quick Start
17

Save and Recall

Five group setups can be saved in memory. The contents of the setup file including:

⚫

Independent/series/parallel mode

⚫

Output voltage/current value

⚫

Timer setup

Save setup

Operation steps:

1.

Set the state
that you wanted;

2.

Short press “IP/Store” button and then long press “IP/Store” button to enter

Store/Recall interface;

3.

Press direction button to move the cursor to “FILE CHOICE”

4.

Select file store position(FILE1~FILE5) by revolving the multi-function

knob;

5.

Press direction button to move the cursor to “OPER CHOICE”;

6.

Move the cursor to “STORE” by revolving the multi-function knob, and then

press it to save the
current setup.

Recall setup

Operation steps:

1.

Short press “IP/Store” button and then long press “IP/S
tore” button to enter

Store/Recall interface;

2.

Press direction button to move the cursor to “FILE CHOICE”

3.

Select the wanted file by revolving the multi-function knob;

4.

Press direction button to move the cursor to “OPER CHOICE”;

5.

Move the cursor to “RECALL” by

revolving the multi-function knob, and

then press it to save the
current setup.

Note:

I
f you want to delete the file that has been saved, please go on with

step 3 above, select
“DELETE” and then press it.

---

## 第 25 页

18

SPD3000X Quick Start

Timer

The timer works in the Independent mode,
and can save five timing setups,

each of which is
independent from each other. You can set any voltage/current

value within the range as you want.
The timer supports consecutive output,

and the longest time of each group is 10000s.

Setup timer

Operation steps:

1.

Press “TIMER” to enter the Timer Setup interface, and the indicator light

turns bright immediately;

2.

Press “1
”
/

“
2” button to select the wanted channel;

3.

Move the cursor to select the wanted parameter(voltage/current/time) by

pressing the di
rection
button;

4.

Set the corresponding value through “Fine” button and .multi-function knob

5.

Press “Timer” again to exit current interface.

Turn on/off the Timer

Method 1:

1.

Press “1”/

“
2” button to select the wanted channel in the main interface;

2.

Move
cursor to “TIMER” menu by pressing the direction button
;

3.

Revolve the multi-function knob to make the Timer state to “ON”;

4.

Press the knob to start the Timer
;

5.

Revolve the multi-function knob to make the Timer state to
“
OFF
”
,

Press
the knob to turn off the
Ti
mer
.

---

## 第 26 页

SPD3000X Quick Start
19

Method 2:

1.

Press “Timer” button to enter timer interface;

2.

Press “1”/

“
2” button to select the wanted channel
;

3.

Press the multi-function knob to start the Timer
;

4.

Press the knob again to turn off the Timer
;

If press the “on/off” button to turn off t
he output when the timer is running, then the countdown will
stop. And the countdown will continue when the channel

output is turn on again.

The Timer will automatically turn off when the time reduces to 0.

Note:

The timer function is invalid when the series mode or parallel mode is

turn on.

---

## 第 27 页

20

SPD3000X Quick Start

Waveform display

SPD3303X/3303X-E can display the changing of current voltage and current in

real time in the form
of curve drawing.

Operation steps:

1.

Select CH1/CH2, and
then set voltage/current parameter;

2.

Press “Wavedisp” button to enter Waveform Display interface, and the

indicator light turns bright
immediately.

3.

Press CH1/CH2 “on/off” button to turn on the output, the corresponding

indicator light turns bright
immediate
ly and you can observe the real-time

changing of current voltage/current.

Waveform interface:

Note:

Yellow line means voltage, green line means current, and axis of

ordinate means voltage or
current value (0~32V/0~3.2A).

---

## 第 28 页

SPD3000X Quick Start
21

Version information

Short pre
ss

button to enter Version Information interface, which is

shown below:

Long press

button in any interface to open keylock function, which will

make all the keys
invalid, and the graphic logo of “lock” will display at the same

time.

Long press

b
utton again to close the keylock function and the graphic

logo of “lock” will
disappear at the same time.

---

## 第 29 页

22

SPD3000X Quick Start

Upgrade firmware

The software of the instrument is upgraded with a fixed name file via PC

management software with
USB or LAN. The upgrade
method is below:

Upgrade in normal Interface

1.

Open the EasyPower software after USB line or network cable having been

connected perfectly,
and make sure the instrument is connected with the

software normally;

2.

Click Version and then choose Upgrade in the dr
op-down menu to enter the

firmware upgrade
dialogue; See figure 1:

Figure
1

3.

Figure 2 shows the firmware upgrade dialog. Choose “Normal Mode” and

click file choosing icon

, a dialog will popup

as it shows in figure 3 and

then select the file to be upgraded which
must have a postfix .ADS;

---

## 第 30 页

SPD3000X Quick Start
23

Figure
2

Figure
3

4.

As it shows in figure 4, click “Upgrade”, a dialog will popup

as it shows in

figure 5

and then select
the upgrade method
—
USB

USBTMC

or LAN

VXI11

. The upgrade is finished when th
e
progress bar complete and the
instrument will run the version after upgrade.

---

## 第 31 页

24

SPD3000X Quick Start

Figure
4

Figure
5

Upgrade Via Guide Procedure

Upgrade via guide procedure also can be used if the method above is failed.

Specific steps are below:

1.

Press the knob before powering on the
instrument, and the turn on the

instrument and it will enter
t
he guide procedure mode.

2.

After enter the guide procedure mode, t
he upgrade method is almost the

same as the first one.
But when the dialog

popup as it shows in Figure 2,

choose “Fireware Mode”. Refer to method 1
on other operation step.

---

## 第 32 页

SPD3000X Quick Start
25

Remote control

SP
D3303X/3303X-E support communicatio
n with computer through USB and

LAN interface on the
rear panel.

SCPI (Standard Commands for Programmable

Instruments) is an ASCII-based

programming
language, which can be used t
o control power supply remotely

by computer

installed with EasyPowe
r
software or NI (Measurement &

Automation).

In this chapter, we mainly in
troduce and illustrate the SCPI

SPD3303X/3303X-E support

Syntax Conventions

Most commands are a mixture of upper-
case and lower-case letters. The

upper-case letters indicate
the command's abbreviated spelling, which yields

shorter program lines. For better program
readability, use the

long form. For

example:

[{CH1|CH2}:]VOLTage <voltage>

For the keyword VOLTage, you can type VOLT or VOLTage in any c
ombination

of upper-
or lower-case letters. Therefore, VolTaGe, volt and Volt are all

acceptable. Other forms, such as VOL and
VOLTAG, will generate an error.

⚫

Braces (

{ }
) enclose the parameter choices. The braces are not sent with

the command string.

⚫

A
vertical bar (

|
) separates parameter choices. For example, {CH1|CH2}

in the above command
indicates that you ca
n specify a channel. The bar is

not sent with the command string.

⚫

Angle brackets (

< >
) indicate that you must specify a value for the

enclose
d parameter. For
example, the a
bove syntax statement shows the

<voltage> parameter in angle brackets. Y
ou
must specify a value for the

parameter (for example " CH1:VOLT 1
0"). The angle brackets are
not

sent with the command string.

⚫

Optional parameters are enclosed in square brackets (

[ ]
). If you do not

specify a value for an
optional parameter, the instrument uses a default

value. For example, {CH1|CH2} in the above
command can be omitted (for

example, "VOLT 10"). In this case
, th
e command would word on
the

current channel. The brackets are not sent with the command string.

---

## 第 33 页

26

SPD3000X Quick Start

Command list

1.

*IDN?

2.

*SAV

3.

*RCL

4.

INSTrument Subsystem

5.

MEASure Subsystem

6.

CURRent Subsystem

7.

VOLTage Subsystem

8.

OUTPut Subsystem

9.

TIMEr Subsystem

10.

SYSTem Subsystem

11.

IPadd
r Subsystem

12.

MASKaddr Subsystem

13.

GATEaddr Subsystem

14.

DHCP Subsystem

---

## 第 34 页

SPD3000X Quick Start
27

Command description

1.

*IDN?

Command format

*IDN?

Description

Query the manufact
urer, product type, series No.,

software version and
hardware version

Return Info

Manufacturer,
product type
, series No., software version,

hardware version

Typical Return

Siglent Technolo
gies, SPD3303X, SPD00001130025,

1.01.01.01.02,V3.0

2.

*SAV

Command format

*SAV {1|2|3|4|5}

Description

Save current state in nonvolatile memory

Example

*SAV 1

3.

*RCL

Command format

*RCL {1|2|3|4|5}

Description

Recall state that
had been saved from nonvolatile

memory.

Example

*RCL 1

4.

INSTrument

Command format

INSTrument {CH1|CH2}

Description

Select the channel that will be operated.

Example

INSTrument CH1

Command format

INSTrument?

Description

Query the current operating channel

Example

INSTrument?

Typical Return

CH1

---

## 第 35 页

28

SPD3000X Quick Start

5.

MEASure

Command format

MEASure:CURRent? [{CH1|CH2}]

Description

Query current value for specified channel, if
there is no

specified channel,
query the current channel

Example

MEASure:CURRent? CH1

Typical Return

3.000

Command format

MEASure:VOLTage? [{CH1|CH2}]

Description

Query voltage value for sp
ecified channel, if there is no

specified channel,
query
the current channel

Example

MEASure:VOLTage? CH1

Typical Return

30.000

Command format

MEASure:POWEr? [{CH1|CH2}]

Description

Query power value for sp
ecified channel, if there is no

specified channel,
query the current channel.

Example

MEASure:POWEr? CH1

Typical Return

90.000

6.

CURRent

Command format

[{CH1|CH2}:]CURRent <current>

Description

Set current value of the selected channel

Example

CH1:CURRent 0.5

Command format

[{CH1|CH2}:]CURRent?

Description

Query the current value of
the selected channel.

Example

CH1:CURRent?

Typical Return

0.500

---

## 第 36 页

SPD3000X Quick Start
29

7.

VOLTage

Command format

[{CH1|CH2}:]VOLTage <voltage>

Description

Set voltage value of the selected channel

Example

CH1:VOLTage 25

Command format

[{CH1|CH2}:]VOLTage?

Description

Query the voltage value of the selected channel.

Example

CH1:VOLTage?

Typical Return

25.000

8.

OUTPut

Command format

OUTPut {CH1|CH2|CH3},{ON|OFF}

Description

Turn on/off the specified channel output.

Example

OUTPut CH1,ON

Command
format

OUTPut:TRACK {0|1|2}

Description

Select operation mode. Parameters {0|1|2} mean

independent, series and
parallel respectively

Example

OUTPut:TRACK 0

Command format

OUTPut:WAVE {CH1|CH2},{ON|OFF}

Description

Turn on/off the Waveform
Display function of specified

channel

Example

OUTPut:WAVE CH1,ON

9.

TIMEr

Command format

TIMEr:SET

{CH1|CH2},{1|2|3|4|5},<voltage>,<current>,<time>

Description

Set timing parameters of specified channel, including

group{1|2|3|4|5},

---

## 第 37 页

30

SPD3000X Quick Start

voltage,
current, time

Example

TIMEr:SET CH1,2,3,0.5,2

Command format

TIMEr:SET? {CH1|CH2},{1|2|3|4|5};

Description

Query the voltage/current/time parameters of spec
ified

group of specified
channel

Example

TIMEr:SET? CH1,2

Typical Return

3,0.5,2

Command format

TIMEr {CH1|CH2},{ON|OFF};

Description

Turn on/off Timer function of specified channel

Example

TIMEr CH1,ON

10.

SYSTem

Command format

SYSTem:ERRor?

Description

Query the error
code and the information of the

equipment.

Typical Return

0 No
Error

Command format

SYSTem:VERSion?

Description

Query the software version of the equipment

Typical Return

1.01.01.01.02

Command format

SYSTem:STATus?

Description

Query the current working state of the equipment.

Typical Return

0x0224

Note

The
return info is hex
adecimal format, but the actual

state is binary, so you
mus
t change the return info into a

binary. The state corres
pondence
relationship is as

follow.

---

## 第 38 页

SPD3000X Quick Start
31

Bit No

Corresponding state

0

0: CH1 CV mode;

1: CH1 CC mode

1

0: CH2 CV mode;

1: CH2 CC mode

2
,3

01: Independent mode;

10: Parallel mode

4

0: CH1 OFF
;

1: CH1 ON

5

0: CH2 OFF
;

1: CH2 ON

6

0: TIMER1 OFF
;

1: TIMER1 ON

7

0: TIMER2 OFF
;

1: TIMER2 ON

8

0: CH1 digital display;

1: CH1 waveform diplay

9

0: CH2 digital display;

1: CH2 waveform diplay

11.

IPaddr

Command format

IPaddr <IP address>

Description

Assign a static Interne
t Protocol (IP) address for the

instrument

Example

IPaddr 10.11.13.214

Note

The command is invalid when the state of DHCP is
on

Command format

IPaddr?

Description

Query the current IP address of the instrument

Typical Return

10.11.13.214

12.

MASKaddr

Command format

MASKaddr <NetMasK>

Description

Assign a subnet mask for the instrument

Example

MASKadd

255.255.255.0

Note

The command is invalid when the state of DHCP is on

---

## 第 39 页

32

SPD3000X Quick Start

Command format

MASKaddr?

Description

Query the current subnet mask of the instrument

Typical Return

255.255.255.0

13.

GATEaddr

Command format

GATEaddr <GateWay>

Description

Assign a gateway for the instrument

Example

GATEaddr 10.11.13.1

Note

The command is invalid when the state of DHCP is on

Command format

GATEaddr?

Description

Query the current gateway of the instrument

Typical Return

10.11.13.1

14.

DHCP

Command format

DHCP {ON|OFF}

Description

Assign the network para
meters (such as the IP address)

for the instrument
automatically.

Example

DHCP ON

Command format

DHCP?

Description

Query whether t
he automatic network parameters

configuration function is
turn on

Typical Return

DHCP:ON

---

## 第 40 页

SPD3000X Quick Start
33

Troubleshooting

Question 1:

What to do if a short circuit on output terminal occurs?

Answer 1:

There are over current protection and
short circuit protection inside

the power,
so
current will be controlled in safety range.

Question 2:

Is it abnormal that the CH3 overload indicator is lit?

Answer 2:

No, that only means the current v
alue reaches 3.2A, which is the

maximum value
within its range, a
nd now power supply can be
used

continuously with the
suggestion that decrease the output load.

Question 3:

Is it normal that in the series mode, voltage and current value of a

channel is
respective 0V and not 0A, while that
of another channel are both not

0?

Answer 3:

Yes,
because when current output load is higher than the limited

current value,
the working mode turns to CC from CV.

Question 4:

How to deal with the upgrade failed?

Answer 4:

Upgrade via guide procedure can be
used if the upgrade failed (see

detail in
“2.11 Upgrade firmware”).

Question 5:

Why the practical value is not th
e same with the set value (over

performance
standard) and even changes slowly on startup?

Answer 5:

It’s normal. On startup, components i
nside the instrument are in the

process of
ge
tting stable and readings will be stable about 30 minutes later.

Question 6:

What if the circuit air switch turns off automatically when power

on?

Answer 6:

First of all, make sure whether the rat
ing of the air switch is proper

or not (For
instance: the rating of air switch

B and C should be respectively

over 16A and
10A). If the failure still exits beyond
the reason, check if there is a

short circuit,
or return it to the factory to have it repaired by qualified personnel.

---

## 第 41 页

34

SPD3000X Quick Start

Service and Sup
port

Maintain summary

SIGLENT

warrants that the products that it manu
factures and sells will be free

from defects in
materials and workmanship for a period of three years from the

date of shipment from an authorized
SIGLENT

d
istributor. If a product or
CRT

proves defective within the respective period,

SIGLENT

will
provide repair or

replacement as described in the complete warranty statement.

To arrange for service or obtain a copy of the complete warranty statement, please contact your
nearest
SIGLENT

sales and service office. Except as

provided in this summary or the applica
ble
warranty Statement,
SIGLENT

makes no warranty of any kind, express or implied, inclu
ding without
limitation

the implied warranties of merchantability and fitne
ss for a particula
r purpose. In

no Event
shall
SIGLENT

be liable for indirect, special or Consequential

damages

---

## 第 42 页

SPD3000X Quick Start
35

Contact SIGLENT

Headquarters:

SIGLENT Technologies Co., Ltd

Add: Bldg No.4 & No.5, Antongda Industrial Zone, 3rd Liuxian Road,

Bao'an District, Shenzhen, 51810
1, China

Tel: + 86 755 3688 7876

Fax: + 86 755 3359 1582

Email: sales@siglent.com

Website: int.siglent.com

North America:

SIGLENT Technologies America, Inc

6557 Cochran Rd Solon, Ohio 44139

Tel: 440-398-5800

Toll Free: 877-515-5551

Fax: 440-399-1211

Emai
l: info@siglentna.com

Website: www.siglentna.com

Europe:

SIGLENT Technologies Germany GmbH

Add: Staetzlinger Str.  70

86165 Augsburg, Germany

Tel: +49(0)-821-666 0 111 0

Fax: +49(0)-821-666 0 111 22

Email: info-eu@siglent.com

Website:
www.siglenteu.com

---

## 第 43 页

36

SPD3000X Quick Start

About SIGLENT

SIGLENT

is an international high-tech company, concentrating on R&D, sales,
production and services of electronic test & measurement instruments.

SIGLENT first began developing digital oscilloscopes independently in 2002.
After more than a decade of continuous d
evelopment, SIGLENT has extended
its product line to include digital oscilloscopes, isolated handheld
oscilloscopes, function/arbitrary waveform generators, RF/MW signal
generators, spectrum analyzers, vector network analyzers, digital multimeters,
DC powe
r supplies, electronic loads and other general purpose test
instrumentation. Since its first oscilloscope was launched in 2005, SIGLENT
has become the fastest growing manufacturer of digital oscilloscopes. We
firmly believe that today SIGLENT is the best v
alue in electronic test &
measurement.

Headquarters:

SIGLENT Technologies Co., Ltd

Add: Bldg No.4 & No.5, Antongda Industrial
Zone, 3rd Liuxian Road, Bao'an District,
Shenzhen, 518101, China

Tel: + 86 755 3688 7876

Fax: + 86 755 3359 1582

Email: sales@s
iglent.com

Website: int.siglent.com

North America
:

SIGLENT Technologies America, Inc

6557 Cochran Rd Solon, Ohio 44139

Tel: 440-398-5800

Toll Free: 877-515-5551

Fax: 440-399-1211

Email: info@siglent
na
.com

Website: www.siglentna.com

Europe:

SIGLENT
Technologies Germany GmbH

Add: Staetzlinger Str.  70

86165 Augsburg, Germany

Tel: +49(0)-821-666 0 111 0

Fax: +49(0)-821-666 0 111 22

Email: info-eu@siglent.com

Website: www.siglenteu.com

---

## 实测笔记（2026-12-14，本机实验室组网实测）

设备: SPD3303X-E（SN SPD3XHB2160798，固件 1.01.01.02.01R3）@ 169.254.102.100（AutoIP 链路本地地址，掩码须 /16）

**网络栈实测结论（重要）**：
- TCP 5025/5024/80/22 全部关闭——**没有开放 socket 服务**，网上"SPD3303X-E 可用 5025 裸 socket"的说法不成立（鼎阳官方应用笔记明确 SPD3000X/XE 系列有 LAN 但未开放套接字）。
- 只开放 111(portmap) + 9009；9009 = **VXI-11 DEVICE_CORE**（prog=0x0607AF=395183, vers=1）。控制必须走 VXI-11。
- 该固件的 portmap 实现残缺：GETPORT 对任何程序号都返回 9009，DUMP 注册表为空。
- python-vxi11 (alexforencich) 可正常驱动；Python 3.13 已移除 xdrlib，需 shim（见 `tools/Spd3303SelfTest/spd_client.py`，自带 Packer/Unpacker 兼容层方案）。
- 设备 VXI-11 服务端是单线程：频繁建/断连接会把它卡死（表现为后续请求无应答挂起）。客户端要**单连接长持有 + destroy_link 收尾**，并给 socket 设超时防挂死。
- python-vxi11 的 `Instrument` 封装在本机上偶发读回空串/挂死；`tools/Spd3303SelfTest/spd_client.py` 里的底层封装（create_link→device_write→device_read 全程显式）实测稳定。

**SCPI 语法实测**：
- 开关输出标准语法是**逗号分隔**：`OUTPut CH1,ON` / `OUTPut CH1,OFF`。`CH1:OUTP ON` 会被静默接受但**不生效**（无错误、无输出变化）。
- `OUTP?`/`OUTPut? CH1` 状态查询本固件未实现（返回空），手册 QuickStart 也未记载；`*LRN?`（学习状态）同样不支持。
- **状态回读用未文档化的 `SYST:STAT?`**（返回 16 进制如 "0x14"，2026-12-14 实测位图）：
  - bit2-3 = 跟踪模式：0x04=分开 / 0x0C=串联 / 0x08=并联
  - bit4 (0x10) = CH1 输出 ON；bit5 (0x20) = CH2 输出 ON
  - CH3 输出状态在寄存器中**无对应位**（CH3 ON/OFF 寄存器不变），只能由上位机记录写入值
  - 串联模式下两路输出联动：开 CH1 时 bit4+bit5 同时置位（实测 0x14→0x3C 现象）
- `SYST:VERS?` 回固件版本；`SYST:ERR?` 队列对不识别命令记 "3 Command keywords were not recognized"（应答体仍为空）。
- `MEASure:VOLTage?/CURRent?/POWEr? [{CH1|CH2}]`、`CH1:VOLTage?`、`SYSTem:ERRor?`、`*IDN?` 实测全部正常。
- 输出 ON 且空载时 `MEAS:VOLT? CH1` 回读设定电压（实测 3.30）；OFF 后回 0.00。注意测量管线对输出切换有数秒迟滞（前面板显示刷新节奏），切换后立即回读可能拿到旧值。
- `APPL? CH1` 返回空（未实现）。

**CH3 远程开关结论（2026-12-14 排查）**：
- 手册 QuickStart 记载 `OUTPut {CH1|CH2|CH3},{ON|OFF}`，但**本机固件 1.01.01.02.01R3 对 CH3 一律拒绝**：
  实测 `OUTP CH3,ON` / `OUTPut CH3,ON` / `CH3:OUTP ON` / `OUTP:CH3 ON` / `OUTP 3,ON` / `OUTP ON,CH3` / `OUTP ALL,ON`
  七种形式全部在 SYST:ERR? 队列记 "3 Command keywords were not recognized"，传输层无任何异常（VXI-11 写入正常应答），
  上位机极易误以为成功。
- **根因（官方固件修订历史，siglenteu.com SPD3303X/X-E Firmware Revise History）**：
  固件 **1.01.01.02.03（2016-12-02）才加入 "Add CH3's on/off control by SCPI command"**——
  本机 1.01.01.02.01R3 早于该版本，手册（新版）与固件（旧版）不符。
- 解决路径：升级固件到 ≥1.01.01.02.03（如 1.01.01.02.07R2，2021 版，还附带 OCP 与 USB 稳定性修复；
  注意 1.01.01.03.10 仅支持 V6.1 硬件，勿刷）。不升级则 CH3 只能面板 On/Off 键控制。
- 应用侧处理（ScopeWorkbench）：连接后从 *IDN? 解析固件版本自动判断（SpdController.SupportsCh3Output），
  旧固件禁用电源卡 CH3 输出键并提示用面板；CH3 写入后查 SYST:ERR? 确认被接受，静默拒绝时按键回弹并报错。


**本机 Python 运行方式**（venv 无 python.exe，用基础解释器 + PYTHONPATH）:
```
set PYTHONPATH=C:\Users\hp\.workbuddy\binaries\python\envs\default\Lib\site-packages
C:\Users\hp\.workbuddy\binaries\python\versions\3.13.12\python.exe tools\Spd3303SelfTest\selftest.py
```

**实验室全网设备清单**（交换机组网，无 DHCP，AutoIP 169.254/16）：
| 设备 | 型号 | 地址 | 端口/方式 |
|---|---|---|---|
| 信号发生器 | RIGOL DG4102 | 169.254.102.87 | TCP 5555 SCPI-raw |
| 示波器 | RIGOL MSO5354 | 169.254.164.194 | TCP 5555 SCPI-raw |
| 直流电源 | Siglent SPD3303X-E | 169.254.102.100 | VXI-11 (prog 395183 @ 9009) |
| PC | — | 169.254.167.217 | 掩码 255.255.0.0 |

