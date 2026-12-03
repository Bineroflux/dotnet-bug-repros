// Writes a copy of System.Net.HttpListener.dll in which the constructor of the managed
// HttpEndPointListener sets _prefixes and _unregisteredConnections before it starts the first
// Accept, the same change as the proposed source fix:
//
//     _prefixes = new Dictionary<ListenerPrefix, HttpListener>();      // moved up
//     _unregisteredConnections = new HashSet<HttpConnection>();        // moved up
//
//     SocketAsyncEventArgs args = new SocketAsyncEventArgs();
//     args.UserToken = this;
//     args.Completed += OnAccept;
//     Accept(args);
//
// usage: PatchHttpListener <System.Net.HttpListener.dll> <output path> [--unchanged]
//
// --unchanged writes the copy the same way (plain IL, not ReadyToRun, not signed) but leaves the
// constructor as it is: a control that shows the rewrite alone does not change the outcome.

using Mono.Cecil;
using Mono.Cecil.Cil;

bool unchanged = args.Length == 3 && args[2] == "--unchanged";
if (args.Length != 2 && !unchanged)
{
    Console.Error.WriteLine("usage: PatchHttpListener <System.Net.HttpListener.dll> <output path> [--unchanged]");
    return 2;
}

var resolver = new DefaultAssemblyResolver();
resolver.AddSearchDirectory(Path.GetDirectoryName(Path.GetFullPath(args[0]))!);
using var module = ModuleDefinition.ReadModule(args[0], new ReaderParameters { AssemblyResolver = resolver });

TypeDefinition type = module.GetType("System.Net.HttpEndPointListener")
    ?? throw new InvalidOperationException("System.Net.HttpEndPointListener not found");
MethodDefinition ctor = type.Methods.Single(m => m.IsConstructor && !m.IsStatic);
var il = ctor.Body.Instructions;
Print("before");

// The two field initializations: ldarg.0; newobj <collection>::.ctor(); stfld <field>
int SetterStart(string field)
{
    int store = il.ToList().FindIndex(i => i.OpCode == OpCodes.Stfld && ((FieldReference)i.Operand).Name == field);
    if (store < 2 || il[store - 1].OpCode != OpCodes.Newobj || il[store - 2].OpCode != OpCodes.Ldarg_0)
        throw new InvalidOperationException($"unexpected IL around the store to {field}");
    return store - 2;
}
int prefixes = SetterStart("_prefixes");
int connections = SetterStart("_unregisteredConnections");
int blockStart = Math.Min(prefixes, connections);
if (Math.Max(prefixes, connections) != blockStart + 3)
    throw new InvalidOperationException("the two field initializations are not next to each other");
List<Instruction> block = il.Skip(blockStart).Take(6).ToList();

// The first Accept starts with: newobj SocketAsyncEventArgs::.ctor()
int accept = il.ToList().FindIndex(i => i.OpCode == OpCodes.Newobj && ((MethodReference)i.Operand).DeclaringType.Name == "SocketAsyncEventArgs");
if (accept < 0 || accept > blockStart)
    throw new InvalidOperationException("the field initializations do not come after the first Accept (already fixed?)");
Instruction anchor = il[accept];

// Nothing may branch into what moves; the constructor has no exception handlers.
if (ctor.Body.HasExceptionHandlers || il.Any(i => i.Operand is Instruction t && (block.Contains(t) || t == anchor)))
    throw new InvalidOperationException("unexpected branches or handlers in the constructor");

if (!unchanged)
{
    ILProcessor processor = ctor.Body.GetILProcessor();
    foreach (Instruction instruction in block)
        processor.Remove(instruction);
    foreach (Instruction instruction in block)
        processor.InsertBefore(anchor, instruction);
    Print("after");
}

// The shipped file is ReadyToRun (with an OS-specific machine type) and signed; the copy is
// plain, architecture-neutral IL and not signed.
module.Attributes = (module.Attributes | ModuleAttributes.ILOnly) & ~(ModuleAttributes.ILLibrary | ModuleAttributes.StrongNameSigned | ModuleAttributes.Required32Bit);
module.Architecture = TargetArchitecture.I386;
module.Write(args[1]);
Console.WriteLine($"wrote {args[1]}");
return 0;

void Print(string label)
{
    Console.WriteLine($"HttpEndPointListener..ctor, {label}:");
    foreach (Instruction instruction in il)
        Console.WriteLine($"  {instruction}");
}
