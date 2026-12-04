using Reprise;

// Stop inside the production atomic writer after making an incomplete document
// visible to the filesystem. The parent kills this process while the stream is open.
CassetteStore.WriteAtomically(args[0], output =>
{
    output.Write("{\"formatVersion\":1,\"exchanges\":["u8);
    output.Flush(flushToDisk: true);
    File.WriteAllText(args[1], "ready");
    Thread.Sleep(TimeSpan.FromSeconds(45));
    throw new TimeoutException("The parent did not terminate the incomplete write.");
});
