using Blood.Generated;
using mathlib;

var sum = Ns_mathlib.add(20, 22);
var hello = Ns_mathlib.greet("dotnet");
var p = new Pair { a = 3, b = 1 };
var scaled = Ns_mathlib.scale(p, 7);
var moved = Ns_mathlib.offset(p, 8);
var swapped = Ns_mathlib.apply(moved, pair => new Pair { a = pair.b, b = pair.a });
var observed = 0;
Ns_mathlib.visit(swapped, pair => observed = pair.a + pair.b);
if (observed != 12 || swapped.a != 1 || Ns_mathlib.head([p, moved]).a != 3) return 1;
var first = Ns_mathlib.first_even(9);
Console.WriteLine($"{sum} {hello} {scaled} {first}");
return sum == 42 && hello == "hi dotnet" && scaled == 22 && first == 0 ? 0 : 1;
